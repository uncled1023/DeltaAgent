package main

import (
	"cmp"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/util/exhttp"

	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/events"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

// Google Messages through the "Messages for web" protocol (libgm). Google dropped QR pairing,
// so pairing uses the user's Google sign-in cookies plus an emoji tapped on the phone.

var gmCookieNames = []string{"SID", "HSID", "OSID", "SSID", "APISID", "SAPISID", "__Secure-1PSIDTS"}
var gmRequiredCookies = []string{"SID", "HSID", "OSID", "SSID", "APISID", "SAPISID"}

func gmCookiesPath() string { return filepath.Join(bridgeDir, "gmessages-cookies.json") }
func gmSessionPath() string { return filepath.Join(bridgeDir, "gmessages-session.json") }

var gmSaveLock sync.Mutex

func saveGMSession(ad *libgm.AuthData) error {
	gmSaveLock.Lock()
	defer gmSaveLock.Unlock()
	raw, err := json.Marshal(ad)
	if err != nil {
		return err
	}
	tmp := gmSessionPath() + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, gmSessionPath())
}

// pairGMessages (command line): cookies file → pairing → tap the printed emoji on the phone.
func pairGMessages(ctx context.Context, log zerolog.Logger) error {
	cookies, err := gmPairingCookies()
	if err != nil {
		return err
	}
	if err := gmPair(ctx, log, cookies, func(emoji string) {
		fmt.Printf("\nPAIRING EMOJI: %s\nOn the phone, Google Messages shows a few emoji: tap %s.\n\n", emoji, emoji)
	}); err != nil {
		return err
	}
	fmt.Println("PAIRED. Session saved to", gmSessionPath())
	return nil
}

// gmPairingCookies: the cookies the running bridge kept fresh (in the session) if there are any,
// else the user's cookie file.
func gmPairingCookies() (map[string]string, error) {
	if raw, err := os.ReadFile(gmSessionPath()); err == nil {
		ad := &libgm.AuthData{}
		if json.Unmarshal(raw, ad) == nil && ad.HasCookies() && len(missing(ad.Cookies, gmRequiredCookies)) == 0 {
			return ad.Cookies, nil
		}
	}
	cookies, err := loadCookies(gmCookiesPath(), gmCookieNames, "messages.google.com")
	if err != nil {
		return nil, fmt.Errorf("reading %s: %w", gmCookiesPath(), err)
	}
	if m := missing(cookies, gmRequiredCookies); len(m) > 0 {
		return nil, fmt.Errorf("the cookie file is missing %s", strings.Join(m, ", "))
	}
	return cookies, nil
}

// gmPair runs Google-account pairing: onEmoji gets the emoji to tap on the phone; the session is
// saved once the phone confirms.
func gmPair(ctx context.Context, log zerolog.Logger, cookies map[string]string, onEmoji func(string)) error {
	ad := libgm.NewAuthData()
	ad.SetCookies(cookies)
	cli := libgm.NewClient(ad, nil, log, exhttp.SensibleClientSettings)
	cli.SetEventHandler(func(any) {})
	if err := cli.FetchConfig(ctx); err != nil {
		return fmt.Errorf("fetching config: %w", err)
	}
	bg, cancel := context.WithCancel(ctx)
	defer cancel()
	emoji, session, err := cli.StartGaiaPairing(ctx, bg)
	if err != nil {
		return fmt.Errorf("starting pairing: %w", err)
	}
	onEmoji(emoji)
	if _, err := cli.FinishGaiaPairing(ctx, session); err != nil {
		return fmt.Errorf("finishing pairing: %w", err)
	}
	cli.Disconnect()
	return saveGMSession(ad)
}

// startGMessagesPairing (from the app): stops the bridge, pairs, and starts it again. The app
// polls the status for the emoji and the result.
func (m *manager) startGMessagesPairing() {
	m.mu.Lock()
	if s := m.status["gmessages"]; s != nil && s.Pairing != nil && (s.Pairing.State == "starting" || s.Pairing.State == "emoji") {
		m.mu.Unlock()
		return // already pairing
	}
	m.mu.Unlock()
	setPairing := func(p pairingStatus) { m.update("gmessages", func(s *bridgeStatus) { s.Pairing = &p }) }
	setPairing(pairingStatus{State: "starting"})
	go func() {
		log := m.log.With().Str("bridge", "gmessages").Logger()
		cookies, err := gmPairingCookies()
		if err == nil {
			// Stop the running connection first (pairing replaces the session).
			s := m.sups["gmessages"]
			s.mu.Lock()
			if s.cancel != nil {
				s.cancel()
			}
			s.mu.Unlock()
			ctx, cancel := context.WithTimeout(m.ctx, 5*time.Minute)
			defer cancel()
			err = gmPair(ctx, log, cookies, func(emoji string) { setPairing(pairingStatus{State: "emoji", Emoji: emoji}) })
		}
		if err != nil {
			log.Warn().Err(err).Msg("Pairing from the app failed")
			setPairing(pairingStatus{State: "failed", Error: err.Error()})
		} else {
			log.Info().Msg("Paired from the app")
			setPairing(pairingStatus{State: "paired"})
		}
		m.restart("gmessages")
	}()
}

// runGMessages keeps a connection open and forwards messages, reconnecting on errors. It returns
// if the pairing is revoked (status needsPairing: re-pair from the app or pair-gmessages).
func runGMessages(ctx context.Context, log zerolog.Logger, m *manager) {
	for delay := 10 * time.Second; ctx.Err() == nil; delay = min(delay*2, 30*time.Minute) {
		revoked, err := gmSession(ctx, log, m)
		if revoked {
			log.Error().Err(err).Msg("Google Messages pairing is gone; re-pair from the app or run pair-gmessages")
			m.set("gmessages", "needsPairing", "Pairing ended (signed out, or removed on the phone)")
			return
		}
		if ctx.Err() != nil {
			return
		}
		m.set("gmessages", "disconnected", errText(err))
		log.Warn().Err(err).Dur("retryIn", delay).Msg("Google Messages disconnected")
		select {
		case <-ctx.Done():
			return
		case <-time.After(delay):
		}
	}
}

// gmSession runs one connection until it fails. revoked = re-pairing needed.
func gmSession(ctx context.Context, log zerolog.Logger, m *manager) (revoked bool, err error) {
	delta := m.delta
	raw, err := os.ReadFile(gmSessionPath())
	if err != nil {
		return true, err
	}
	ad := &libgm.AuthData{}
	if err := json.Unmarshal(raw, ad); err != nil {
		return true, err
	}
	if !ad.IsGoogleAccount() || !ad.HasCookies() {
		return true, errors.New("session has no Google pairing")
	}

	cli := libgm.NewClient(ad, nil, log, exhttp.SensibleClientSettings)
	sessCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	failed := make(chan error, 1)
	fail := func(err error) {
		select {
		case failed <- err:
		default:
		}
	}
	var revokedFlag bool
	g := &gmForwarder{log: log, delta: delta, cli: cli, convs: map[string]*gmproto.Conversation{}, seen: map[string]bool{}}
	queue := make(chan *libgm.WrappedMessage, 512)

	cli.SetEventHandler(func(raw any) {
		// Called synchronously: no blocking or requests here.
		switch e := raw.(type) {
		case *gmproto.Conversation:
			g.storeConv(e)
		case *libgm.WrappedMessage:
			select {
			case queue <- e:
			default:
				go func() { queue <- e }()
			}
		case *events.AuthTokenRefreshed:
			go func() { _ = saveGMSession(ad) }()
		case *gmproto.RevokePairData, *events.GaiaLoggedOut:
			revokedFlag = true
			fail(fmt.Errorf("pairing revoked (%T)", e))
		case *gmproto.UserAlertEvent:
			switch e.GetAlertType() {
			case gmproto.AlertType_BROWSER_INACTIVE, gmproto.AlertType_BROWSER_INACTIVE_FROM_TIMEOUT, gmproto.AlertType_BROWSER_INACTIVE_FROM_INACTIVITY:
				// messages.google.com was opened elsewhere: take the session back.
				log.Info().Msg("Messages for web became active elsewhere; reclaiming the session")
				go func() {
					time.Sleep(5 * time.Second)
					if err := cli.SetActiveSession(sessCtx); err != nil {
						log.Warn().Err(err).Msg("SetActiveSession failed")
					}
				}()
			}
		case *events.ListenFatalError:
			if errors.Is(e.Error, events.ErrRequestedEntityNotFound) {
				revokedFlag = true
			}
			fail(e.Error)
		case *events.PingFailed:
			if errors.Is(e.Error, events.ErrRequestedEntityNotFound) {
				revokedFlag = true
				fail(e.Error)
			}
		case *events.PhoneNotResponding:
			log.Warn().Msg("Phone isn't responding (offline?)")
			m.set("gmessages", "disconnected", "Phone isn't responding (off or offline?)")
		case *events.PhoneRespondingAgain:
			log.Info().Msg("Phone is responding again")
			m.set("gmessages", "connected", "")
		}
	})

	if err := cli.FetchConfig(sessCtx); err != nil {
		return false, fmt.Errorf("fetching config: %w", err)
	}
	if err := cli.Connect(sessCtx); err != nil {
		return false, fmt.Errorf("connecting: %w", err)
	}
	m.set("gmessages", "connected", "")
	log.Info().Msg("Google Messages connected")
	m.setGMImporter(func(since time.Time) { g.catchUp(sessCtx, since, 100) })
	defer m.setGMImporter(nil)
	go g.catchUp(sessCtx, m.catchUpFrom("gmessages"), 40)
	defer func() {
		cli.Disconnect()
		_ = saveGMSession(ad)
	}()

	saveTicker := time.NewTicker(30 * time.Minute)  // cookies get refreshed from responses
	defer saveTicker.Stop()
	for {
		select {
		case <-ctx.Done():
			return false, ctx.Err()
		case err := <-failed:
			return revokedFlag, err
		case <-saveTicker.C:
			_ = saveGMSession(ad)
		case m := <-queue:
			g.forward(sessCtx, m, time.Now().Add(-48*time.Hour))
		}
	}
}

type gmForwarder struct {
	log   zerolog.Logger
	delta *deltaClient
	cli   *libgm.Client
	mu    sync.Mutex
	convs map[string]*gmproto.Conversation
	seen  map[string]bool
}

func (g *gmForwarder) storeConv(c *gmproto.Conversation) {
	g.mu.Lock()
	g.convs[c.GetConversationID()] = c
	g.mu.Unlock()
}

func (g *gmForwarder) conv(ctx context.Context, id string) *gmproto.Conversation {
	g.mu.Lock()
	c := g.convs[id]
	g.mu.Unlock()
	if c == nil {
		if fetched, err := g.cli.GetConversation(ctx, id); err == nil {
			g.storeConv(fetched)
			c = fetched
		}
	}
	return c
}

// catchUp fills in everything since `since` (paging back through each conversation): after a
// reconnect (since = the bookmark, at most 48 hours back) or for a history import (since = N days
// back). Delta keeps messages older than 48 hours as context only.
func (g *gmForwarder) catchUp(ctx context.Context, since time.Time, conversations int64) {
	select {
	case <-ctx.Done():
		return
	case <-time.After(5 * time.Second): // let the connection settle
	}
	resp, err := g.cli.ListConversations(ctx, &gmproto.ListConversationsRequest{Count: conversations, Folder: gmproto.ListConversationsRequest_INBOX})
	if err != nil {
		g.log.Warn().Err(err).Msg("Catch-up: couldn't list conversations")
		return
	}
	fetched := 0
	for _, c := range resp.GetConversations() {
		g.storeConv(c)
		if !time.UnixMicro(c.GetLastMessageTimestamp()).After(since) {
			continue
		}
		var cursor *gmproto.Cursor
		for page := 0; page < 60 && ctx.Err() == nil; page++ { // up to 3,000 messages per conversation
			msgs, err := g.cli.FetchMessages(ctx, c.GetConversationID(), 50, cursor)
			if err != nil {
				g.log.Warn().Err(err).Msg("Catch-up: couldn't fetch a conversation")
				break
			}
			oldest := time.Now()
			for _, msg := range msgs.GetMessages() {
				sent := time.UnixMicro(msg.GetTimestamp())
				if sent.Before(oldest) {
					oldest = sent
				}
				if sent.After(since) {
					g.forward(ctx, &libgm.WrappedMessage{Message: msg, IsOld: true}, since)
					fetched++
				}
			}
			if len(msgs.GetMessages()) == 0 || !oldest.After(since) || msgs.GetCursor() == nil {
				break
			}
			cursor = msgs.GetCursor()
		}
	}
	g.log.Info().Int("messages", fetched).Time("since", since).Msg("Caught up")
}

// forward passes one message on to Delta, unless it's older than `oldest`.
func (g *gmForwarder) forward(ctx context.Context, m *libgm.WrappedMessage, oldest time.Time) {
	var fromMe bool
	switch m.GetMessageStatus().GetStatus() {
	case gmproto.MessageStatusType_OUTGOING_COMPLETE, gmproto.MessageStatusType_OUTGOING_DELIVERED, gmproto.MessageStatusType_OUTGOING_DISPLAYED:
		fromMe = true
	case gmproto.MessageStatusType_INCOMING_COMPLETE, gmproto.MessageStatusType_INCOMING_DELIVERED, gmproto.MessageStatusType_INCOMING_DISPLAYED:
	default:
		return // sending, failed, deleted, system events
	}
	sent := time.UnixMicro(m.GetTimestamp())
	if m.IsOld && sent.Before(oldest) {
		return // replays on reconnect older than what we're catching up on
	}
	// The same message arrives again on every status change (delivered, read...).
	g.mu.Lock()
	if g.seen[m.GetMessageID()] {
		g.mu.Unlock()
		return
	}
	g.seen[m.GetMessageID()] = true
	if len(g.seen) > 20000 {
		g.seen = map[string]bool{m.GetMessageID(): true}
	}
	g.mu.Unlock()

	text := strings.TrimSpace(m.GetSubject())
	for _, part := range m.GetMessageInfo() {
		if mc, ok := part.GetData().(*gmproto.MessageInfo_MessageContent); ok {
			text = strings.TrimSpace(text + "\n" + mc.MessageContent.GetContent())
		}
	}
	if text == "" {
		return // media only
	}

	c := g.conv(ctx, m.GetConversationID())
	name, isGroup := "", false
	sender, address := "", ""
	var participants []string
	if c != nil {
		isGroup = c.GetIsGroupChat()
		name = c.GetName() // the contact's name for a one-to-one chat, the group name otherwise
		for _, p := range c.GetParticipants() {
			if !p.GetIsVisible() {
				continue // hidden placeholders ("Unknown sender") for the same person
			}
			pn := cmp.Or(p.GetFullName(), p.GetFirstName(), p.GetFormattedNumber())
			number := cmp.Or(p.GetID().GetNumber(), p.GetFormattedNumber())
			if !p.GetIsMe() {
				if name == "" && !isGroup {
					name = pn
				}
				participants = append(participants, cmp.Or(number, pn))
			}
			if p.GetID().GetParticipantID() == m.GetParticipantID() {
				sender, address = pn, number
			}
		}
	}
	if name == "" {
		g.log.Debug().Str("conversation", m.GetConversationID()).Msg("Skipping a message from an unknown conversation")
		return
	}
	if !fromMe && sender == "" {
		sender = name
	}
	if fromMe {
		address = ""
	}
	g.delta.Send(textBatch{
		App: "gmessages", Conversation: name, IsGroup: isGroup, Kind: "text",
		Messages:     []textIn{{Sender: sender, FromMe: fromMe, Text: text, Time: sent, Address: address}},
		Participants: participants,
	})
}
