package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/util/exhttp"
	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waConsumerApplication"
	"go.mau.fi/whatsmeow/store"
	"go.mau.fi/whatsmeow/store/sqlstore"
	waTypes "go.mau.fi/whatsmeow/types"
	waEvents "go.mau.fi/whatsmeow/types/events"
	waLog "go.mau.fi/whatsmeow/util/log"
	_ "modernc.org/sqlite"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// Facebook Messenger through messagix (Meta's web protocol) for regular chats, plus a registered
// Messenger "device" (whatsmeow, Signal protocol) for end-to-end encrypted chats, which are the
// default for one-to-one chats. Login uses the user's facebook.com (or messenger.com) cookies.

func messengerCookiesPath() string { return filepath.Join(bridgeDir, "messenger-cookies.json") }
func messengerSessionPath() string { return filepath.Join(bridgeDir, "messenger-session.json") }
func messengerStatePath() string   { return filepath.Join(bridgeDir, "messenger-state.json") }
func messengerDBPath() string      { return filepath.Join(bridgeDir, "messenger-e2ee.db") }

type messengerState struct {
	Platform   string `json:"platform"` // "facebook" or "messenger"
	FBID       int64  `json:"fbid"`
	Name       string `json:"name"`
	WADeviceID uint16 `json:"waDeviceId"`
	// OldWADeviceID: the same, as a state saved before the bridge's names were camel case.
	OldWADeviceID uint16 `json:"wa_device_id,omitempty"`
}

func (s *messengerState) platform() types.Platform {
	if s.Platform == "messenger" {
		return types.Messenger
	}
	return types.Facebook
}

func loadMessengerState() (*messengerState, error) {
	raw, err := os.ReadFile(messengerStatePath())
	if err != nil {
		return nil, err
	}
	s := &messengerState{}
	if err := json.Unmarshal(raw, s); err != nil {
		return nil, err
	}
	if s.WADeviceID == 0 {
		s.WADeviceID = s.OldWADeviceID
	}
	s.OldWADeviceID = 0
	return s, nil
}

func saveJSON(path string, v any) error {
	raw, err := json.Marshal(v)
	if err != nil {
		return err
	}
	if err := os.WriteFile(path+".tmp", raw, 0o600); err != nil {
		return err
	}
	return os.Rename(path+".tmp", path)
}

// messengerCookies: the live session (cookies Meta refreshed) if there is one, else the user's file.
func messengerCookies(platform string, preferSession bool) (*cookies.Cookies, error) {
	plat := types.Facebook
	if platform == "messenger" {
		plat = types.Messenger
	}
	if raw, err := os.ReadFile(messengerSessionPath()); preferSession && err == nil {
		c := &cookies.Cookies{}
		if json.Unmarshal(raw, c) == nil && len(c.GetMissingCookieNames()) == 0 {
			c.Platform = plat
			return c, nil
		}
	}
	names := []string{string(cookies.FBCookieXS), string(cookies.FBCookieCUser), string(cookies.MetaCookieDatr)}
	values, err := loadCookies(messengerCookiesPath(), names, "")
	if err != nil {
		return nil, fmt.Errorf("reading %s: %w", messengerCookiesPath(), err)
	}
	c := &cookies.Cookies{Platform: plat}
	m := map[cookies.MetaCookieName]string{}
	for k, v := range values {
		m[cookies.MetaCookieName(k)] = v
	}
	c.UpdateValues(m)
	if missingNames := c.GetMissingCookieNames(); len(missingNames) > 0 {
		return nil, fmt.Errorf("the cookie file is missing %v", missingNames)
	}
	return c, nil
}

// cookieSite: "messenger" if the user's export came from messenger.com, else "facebook".
func cookieSite() string {
	raw, _ := os.ReadFile(messengerCookiesPath())
	var obj map[string]any
	if json.Unmarshal(raw, &obj) == nil {
		if s, ok := obj["site"].(string); ok && strings.EqualFold(s, "messenger") {
			return "messenger"
		}
		return "facebook"
	}
	if strings.Contains(string(raw), "messenger.com") && !strings.Contains(string(raw), "facebook.com") {
		return "messenger"
	}
	return "facebook"
}

func openDeviceStore(ctx context.Context, log zerolog.Logger) (*sqlstore.Container, error) {
	dsn := "file:" + filepath.ToSlash(messengerDBPath()) + "?_pragma=foreign_keys(1)&_pragma=busy_timeout(10000)&_pragma=journal_mode(WAL)"
	db, err := sql.Open("sqlite", dsn)
	if err != nil {
		return nil, err
	}
	db.SetMaxOpenConns(1)
	container := sqlstore.NewWithDB(db, "sqlite3", waLog.Zerolog(log.With().Str("component", "whatsmeow-store").Logger()))
	if err := container.Upgrade(ctx); err != nil {
		return nil, fmt.Errorf("preparing the device store: %w", err)
	}
	return container, nil
}

// loginMessenger (command line): check the cookie file and register the encrypted-chat device once.
func loginMessenger(ctx context.Context, log zerolog.Logger) error {
	name, registered, err := doMessengerLogin(ctx, log)
	if err != nil {
		return err
	}
	fmt.Printf("Logged in as %s.\n", name)
	if registered {
		fmt.Println("Registered a Messenger device for encrypted chats. Messages from now on will reach Delta.")
	} else {
		fmt.Println("The encrypted-chat device was already registered.")
	}
	return nil
}

// doMessengerLogin logs in with the cookie file (the live session is dropped first) and makes
// sure the encrypted-chat device exists, reusing it for the same account. Returns the account name.
func doMessengerLogin(ctx context.Context, log zerolog.Logger) (name string, registered bool, err error) {
	site := cookieSite()
	c, err := messengerCookies(site, false) // the cookie file, not the live session
	if err != nil {
		return "", false, err
	}
	cli := messagix.NewClient(c, log.Level(zerolog.ErrorLevel), &messagix.Config{ClientSettings: exhttp.SensibleClientSettings})
	me, _, err := cli.LoadMessagesPage(ctx)
	if err != nil {
		return "", false, fmt.Errorf("logging in with the cookies: %w", err)
	}
	state := &messengerState{Platform: site, FBID: me.GetFBID(), Name: me.GetName()}
	_ = saveJSON(messengerSessionPath(), cli.GetCookies())

	container, err := openDeviceStore(ctx, log)
	if err != nil {
		return "", false, err
	}
	if old, _ := loadMessengerState(); old != nil && old.FBID == state.FBID && old.WADeviceID != 0 {
		if dev, err := container.GetDevice(ctx, waTypes.JID{User: strconv.FormatInt(state.FBID, 10), Device: old.WADeviceID, Server: waTypes.MessengerServer}); err == nil && dev != nil {
			state.WADeviceID = old.WADeviceID
			return state.Name, false, saveJSON(messengerStatePath(), state)
		}
	}
	id, err := registerDevice(ctx, cli, container, state.FBID)
	if err != nil {
		return "", false, err
	}
	state.WADeviceID = id
	return state.Name, true, saveJSON(messengerStatePath(), state)
}

// messengerNewCookies (from the app's Messenger login screen): save the cookies, log in, and
// restart the Messenger bridge. The cookie values are only written to messenger_cookies.json.
func (m *manager) messengerNewCookies(ctx context.Context, values map[string]string) (string, error) {
	want := map[string]string{}
	for _, k := range []string{"xs", "c_user", "datr"} {
		if v := strings.TrimSpace(values[k]); v != "" {
			want[k] = v
		}
	}
	if len(want) < 3 {
		return "", errors.New("the login didn't produce all of xs, c_user and datr")
	}
	// Keep the old file until the new cookies are known to work.
	old, _ := os.ReadFile(messengerCookiesPath())
	if err := saveJSON(messengerCookiesPath(), want); err != nil {
		return "", err
	}
	s := m.sups["messenger"]
	s.mu.Lock()
	if s.cancel != nil {
		s.cancel()
	}
	s.mu.Unlock()
	name, _, err := doMessengerLogin(ctx, m.log.With().Str("bridge", "messenger").Logger())
	if err != nil && old != nil {
		_ = os.WriteFile(messengerCookiesPath(), old, 0o600)
	}
	m.restart("messenger")
	return name, err
}

func registerDevice(ctx context.Context, cli *messagix.Client, container *sqlstore.Container, fbid int64) (uint16, error) {
	dev := container.NewDevice()
	cli.SetDevice(dev)
	if err := cli.RegisterE2EE(ctx, fbid); err != nil {
		return 0, fmt.Errorf("registering the encrypted-chat device: %w", err)
	}
	if err := dev.Save(ctx); err != nil {
		return 0, err
	}
	return dev.ID.Device, nil
}

// runMessenger keeps Messenger connected, with a full reconnect every 20 hours (as the bridge does).
// It returns when the login stops working (status needsLogin: log in again from the app).
func runMessenger(ctx context.Context, log zerolog.Logger, m *manager) {
	container, err := openDeviceStore(ctx, log)
	if err != nil {
		log.Error().Err(err).Msg("Messenger device store unavailable")
		m.set("messenger", "disconnected", errText(err))
		return
	}
	if st, err := loadMessengerState(); err == nil {
		m.update("messenger", func(s *bridgeStatus) { s.Account = st.Name })
	}
	for delay := 30 * time.Second; ctx.Err() == nil; delay = min(delay*2, time.Hour) {
		started := time.Now()
		fatal, err := messengerSession(ctx, log, m, container)
		if fatal {
			log.Error().Err(err).Msg("Messenger login no longer works; log in again from the app (or save cookies and run login-messenger)")
			m.set("messenger", "needsLogin", "Logged out (cookies expired or the session was ended)")
			return
		}
		if ctx.Err() != nil {
			return
		}
		if time.Since(started) > time.Hour {
			delay = 30 * time.Second // it ran fine for a while: this is a normal reconnect
		} else {
			m.set("messenger", "disconnected", errText(err))
		}
		log.Warn().Err(err).Dur("retryIn", delay).Msg("Messenger disconnected")
		select {
		case <-ctx.Done():
			return
		case <-time.After(delay):
		}
	}
}

type messengerForwarder struct {
	log     zerolog.Logger
	delta   *deltaClient
	cli     *messagix.Client
	myID    int64
	mu      sync.Mutex
	threads map[int64]threadInfo // thread key → name / group
	users   map[int64]string     // FBID → name
	seen    map[string]bool
}

type threadInfo struct {
	name    string
	isGroup bool
}

func messengerSession(ctx context.Context, log zerolog.Logger, m *manager, container *sqlstore.Container) (fatal bool, err error) {
	delta := m.delta
	state, err := loadMessengerState()
	if err != nil {
		return true, err
	}
	c, err := messengerCookies(state.Platform, true)
	if err != nil {
		return true, err
	}
	// messagix warns about every table type it doesn't model; only its errors are worth keeping.
	cli := messagix.NewClient(c, log.Level(zerolog.ErrorLevel), &messagix.Config{ClientSettings: exhttp.SensibleClientSettings})
	me, initial, err := cli.LoadMessagesPage(ctx)
	if err != nil {
		// Logged out, or Meta wants a security check in the browser: needs a fresh login.
		dead := errors.Is(err, httpclient.ErrTokenInvalidated) || errors.Is(err, httpclient.ErrChallengeRequired) ||
			errors.Is(err, httpclient.ErrCheckpointRequired) || errors.Is(err, httpclient.ErrConsentRequired) ||
			errors.Is(err, httpclient.ErrAccountSuspended)
		return dead, fmt.Errorf("loading Messenger: %w", err)
	}
	f := &messengerForwarder{log: log, delta: delta, cli: cli, myID: me.GetFBID(),
		threads: map[int64]threadInfo{}, users: map[int64]string{}, seen: map[string]bool{}}
	f.ingest(initial)
	// Catch up: the first page holds each recent thread's latest messages; pass on any newer than the bookmark.
	since := m.catchUpFrom("messenger")
	upserts, inserted := initial.WrapMessages()
	for _, um := range upserts {
		if um != nil {
			for _, msg := range um.Messages {
				f.forwardTable(msg, since)
			}
		}
	}
	for _, msg := range inserted {
		f.forwardTable(msg, since)
	}

	sessCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	failed := make(chan error, 1)
	var fatalFlag bool
	fail := func(err error, isFatal bool) {
		if isFatal {
			fatalFlag = true
		}
		select {
		case failed <- err:
		default:
		}
	}

	var (
		wa       *whatsmeow.Client
		waLock   sync.Mutex
		e2eeOnce sync.Once
	)
	startE2EE := func() {
		e2eeOnce.Do(func() {
			go func() {
				client, err := f.connectE2EE(sessCtx, state, container, fail)
				if err != nil {
					log.Warn().Err(err).Msg("Encrypted chats unavailable this session")
					return
				}
				waLock.Lock()
				defer waLock.Unlock()
				if sessCtx.Err() != nil {
					client.Disconnect() // the session ended while connecting
					return
				}
				wa = client
			}()
		})
	}

	cli.SetEventHandler(func(_ context.Context, raw any) {
		switch e := raw.(type) {
		case *table.LSTable:
			f.ingest(e)
			_, inserted := e.WrapMessages()
			for _, m := range inserted {
				f.forwardTable(m, time.Time{})
			}
			cli.PostHandlePublishResponse(e)
		case *messagix.ConnectedEvent:
			log.Info().Msg("Messenger connected")
			m.set("messenger", "connected", "")
			startE2EE()
		case *messagix.ReconnectedEvent:
			m.set("messenger", "connected", "")
			startE2EE()
		case *messagix.TransientDisconnectEvent:
			if errors.Is(e.Err, messagix.ErrFatalSocketSyncError) {
				fail(e.Err, false)
			}
		case *messagix.PermanentErrorEvent:
			fail(e.Err, strings.Contains(strings.ToLower(e.Err.Error()), "unauthorized"))
		}
	})
	if err := cli.Connect(sessCtx); err != nil {
		return false, fmt.Errorf("connecting: %w", err)
	}
	defer func() {
		cancel()
		waLock.Lock()
		if wa != nil {
			wa.Disconnect()
		}
		waLock.Unlock()
		cli.Disconnect()
		_ = saveJSON(messengerSessionPath(), cli.GetCookies())
	}()

	refresh := time.NewTimer(20 * time.Hour)
	defer refresh.Stop()
	save := time.NewTicker(30 * time.Minute)
	defer save.Stop()
	for {
		select {
		case <-ctx.Done():
			return false, ctx.Err()
		case err := <-failed:
			return fatalFlag, err
		case <-refresh.C:
			return false, errors.New("scheduled refresh")
		case <-save.C:
			_ = saveJSON(messengerSessionPath(), cli.GetCookies())
		}
	}
}

// connectE2EE loads (or, if it was removed, re-registers) the encrypted-chat device and connects it.
func (f *messengerForwarder) connectE2EE(ctx context.Context, state *messengerState, container *sqlstore.Container,
	fail func(error, bool)) (*whatsmeow.Client, error) {
	var dev *store.Device
	if state.WADeviceID != 0 {
		d, err := container.GetDevice(ctx, waTypes.JID{User: strconv.FormatInt(state.FBID, 10), Device: state.WADeviceID, Server: waTypes.MessengerServer})
		if err != nil {
			return nil, err
		}
		dev = d
	}
	if dev == nil {
		f.log.Info().Msg("Registering a new encrypted-chat device")
		id, err := registerDevice(ctx, f.cli, container, state.FBID)
		if err != nil {
			return nil, err
		}
		state.WADeviceID = id
		_ = saveJSON(messengerStatePath(), state)
	} else {
		f.cli.SetDevice(dev)
	}
	wa, err := f.cli.PrepareE2EEClient()
	if err != nil {
		return nil, err
	}
	wa.AddEventHandler(func(raw any) {
		switch e := raw.(type) {
		case *waEvents.FBMessage:
			f.forwardE2EE(ctx, wa, e)
		case *waEvents.LoggedOut:
			state.WADeviceID = 0 // registered again on the next connection
			_ = saveJSON(messengerStatePath(), state)
			fail(errors.New("encrypted-chat device logged out"), false)
		case *waEvents.ConnectFailure:
			if e.Reason == waEvents.ConnectFailureNotFound {
				state.WADeviceID = 0
				_ = saveJSON(messengerStatePath(), state)
			}
			fail(fmt.Errorf("encrypted-chat connection failed: %v", e.Reason), false)
		case *waEvents.CATRefreshError:
			fail(fmt.Errorf("encrypted-chat token refresh failed: %w", e.Error), false)
		case *waEvents.Connected:
			f.log.Info().Msg("Encrypted chats connected")
		}
	})
	if err := wa.Connect(); err != nil {
		return nil, err
	}
	return wa, nil
}

// ingest remembers thread and contact names from any table Meta sends.
func (f *messengerForwarder) ingest(t *table.LSTable) {
	if t == nil {
		return
	}
	f.mu.Lock()
	defer f.mu.Unlock()
	for _, th := range t.LSDeleteThenInsertThread {
		f.threads[th.ThreadKey] = threadInfo{name: th.ThreadName, isGroup: !th.ThreadType.IsOneToOne()}
	}
	for _, th := range t.LSUpdateOrInsertThread {
		f.threads[th.ThreadKey] = threadInfo{name: th.ThreadName, isGroup: !th.ThreadType.IsOneToOne()}
	}
	for _, c := range t.LSDeleteThenInsertContact {
		if c.GetName() != "" {
			f.users[c.GetFBID()] = c.GetName()
		}
	}
	for _, c := range t.LSVerifyContactRowExists {
		if c.Name != "" {
			f.users[c.ContactId] = c.Name
		}
	}
}

// userName: cached, else asked from Meta (outside the socket's event handler).
func (f *messengerForwarder) userName(ctx context.Context, id int64) string {
	f.mu.Lock()
	name := f.users[id]
	f.mu.Unlock()
	if name != "" || id == 0 {
		return name
	}
	resp, err := f.cli.ExecuteTasks(ctx, &socket.GetContactsFullTask{ContactID: id})
	if err == nil && resp != nil && len(resp.LSDeleteThenInsertContact) > 0 {
		name = resp.LSDeleteThenInsertContact[0].GetName()
		f.mu.Lock()
		f.users[id] = name
		f.mu.Unlock()
	}
	return name
}

func (f *messengerForwarder) firstTime(id string) bool {
	f.mu.Lock()
	defer f.mu.Unlock()
	if f.seen[id] {
		return false
	}
	if len(f.seen) > 20000 {
		f.seen = map[string]bool{}
	}
	f.seen[id] = true
	return true
}

// forwardTable: a regular (not end-to-end encrypted) message.
func (f *messengerForwarder) forwardTable(m *table.WrappedMessage, since time.Time) {
	sent := time.UnixMilli(m.TimestampMs)
	if m.IsAdminMessage || strings.TrimSpace(m.Text) == "" || !sent.After(since) || !f.firstTime("t:"+m.MessageId) {
		return
	}
	if time.Since(sent) > 48*time.Hour {
		return
	}
	threadKey, senderID, text := m.ThreadKey, m.SenderId, m.Text
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer cancel()
		f.mu.Lock()
		th, known := f.threads[threadKey]
		f.mu.Unlock()
		isGroup := known && th.isGroup
		name := th.name
		if !isGroup || name == "" {
			if !isGroup {
				name = f.userName(ctx, threadKey) // a one-to-one thread's key is the other person's id
			}
		}
		if name == "" {
			f.log.Debug().Int64("thread", threadKey).Msg("Skipping a message from an unnamed thread")
			return
		}
		fromMe := senderID == f.myID
		sender := ""
		if !fromMe {
			sender = f.userName(ctx, senderID)
		}
		f.delta.Send(textBatch{App: "messenger", Conversation: name, IsGroup: isGroup, Kind: "text",
			Messages:  []textIn{{Sender: sender, FromMe: fromMe, Text: text, Time: sent}},
			ThreadRef: strconv.FormatInt(threadKey, 10)})
	}()
}

// forwardE2EE: a message from an end-to-end encrypted chat.
func (f *messengerForwarder) forwardE2EE(ctx context.Context, wa *whatsmeow.Client, e *waEvents.FBMessage) {
	ca, ok := e.Message.(*waConsumerApplication.ConsumerApplication)
	if !ok {
		return // metadata syncs, receipts, edits...
	}
	content := ca.GetPayload().GetContent()
	text := content.GetMessageText().GetText()
	if text == "" {
		text = content.GetExtendedTextMessage().GetText().GetText()
	}
	if strings.TrimSpace(text) == "" || !f.firstTime("e:"+e.Info.ID) || time.Since(e.Info.Timestamp) > 48*time.Hour {
		return
	}
	info := e.Info
	go func() {
		ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
		defer cancel()
		var name string
		if info.IsGroup {
			if g, err := wa.GetGroupInfo(ctx, info.Chat); err == nil {
				name = g.Name
			}
		} else if id, err := strconv.ParseInt(info.Chat.User, 10, 64); err == nil {
			name = f.userName(ctx, id)
		}
		if name == "" {
			f.log.Debug().Str("chat", info.Chat.String()).Msg("Skipping an encrypted message from an unnamed chat")
			return
		}
		sender := ""
		if !info.IsFromMe {
			if id, err := strconv.ParseInt(info.Sender.User, 10, 64); err == nil {
				sender = f.userName(ctx, id)
			}
			if sender == "" {
				sender = info.PushName
			}
		}
		f.delta.Send(textBatch{App: "messenger", Conversation: name, IsGroup: info.IsGroup, Kind: "text",
			Messages:  []textIn{{Sender: sender, FromMe: info.IsFromMe, Text: text, Time: info.Timestamp}},
			ThreadRef: info.Chat.User})
	}()
}
