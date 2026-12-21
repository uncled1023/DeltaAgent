package main

import (
	"context"
	"crypto/rand"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/rs/zerolog"
)

// Status of one bridge, as shown in the app (Settings → Message bridges).
type bridgeStatus struct {
	State       string         `json:"state"` // notSetUp, connecting, connected, disconnected, needsPairing, needsLogin
	Detail      string         `json:"detail,omitempty"`
	Account     string         `json:"account,omitempty"`
	Since       time.Time      `json:"since"`
	LastMessage *time.Time     `json:"lastMessage,omitempty"`
	Pairing     *pairingStatus `json:"pairing,omitempty"`
}

// Google Messages re-pairing started from the app.
type pairingStatus struct {
	State string `json:"state"` // starting, emoji, paired, failed
	Emoji string `json:"emoji,omitempty"`
	Error string `json:"error,omitempty"`
}

// manager runs each bridge under a supervisor and serves the local control API that Delta uses.
type manager struct {
	ctx   context.Context
	log   zerolog.Logger
	delta *deltaClient

	mu        sync.Mutex
	status    map[string]*bridgeStatus
	sups      map[string]*supervisor
	delivered map[string]time.Time // per bridge: newest message Delta has accepted (the catch-up bookmark)
	gmImport  func(since time.Time) // history import on the live Google Messages connection (nil when down)
	senders   map[string]func(ctx context.Context, to, text string) error // live outbound senders keyed by channel
}

func (m *manager) setGMImporter(f func(since time.Time)) {
	m.mu.Lock()
	m.gmImport = f
	m.mu.Unlock()
}

func (m *manager) setSender(channel string, f func(ctx context.Context, to, text string) error) {
	m.mu.Lock()
	if m.senders == nil {
		m.senders = map[string]func(ctx context.Context, to, text string) error{}
	}
	if f == nil {
		delete(m.senders, channel)
	} else {
		m.senders[channel] = f
	}
	m.mu.Unlock()
}

func newManager(ctx context.Context, log zerolog.Logger) *manager {
	m := &manager{
		ctx: ctx, log: log,
		status: map[string]*bridgeStatus{}, sups: map[string]*supervisor{}, delivered: map[string]time.Time{},
		senders: map[string]func(ctx context.Context, to, text string) error{},
	}
	if raw, err := os.ReadFile(bookmarkPath()); err == nil {
		_ = json.Unmarshal(raw, &m.delivered)
	}
	m.delta = newDeltaClient(log, m.messageSent)
	return m
}

func bookmarkPath() string { return filepath.Join(bridgeDir, "delivered.json") }

// catchUpFrom: where a bridge's catch-up starts after a reconnect or restart: the newest message
// Delta accepted, but no further back than 48 hours (what Delta reads anyway).
func (m *manager) catchUpFrom(app string) time.Time {
	m.mu.Lock()
	defer m.mu.Unlock()
	floor := time.Now().Add(-48 * time.Hour)
	if t := m.delivered[app]; t.After(floor) {
		return t
	}
	return floor
}

func (m *manager) set(name, state, detail string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	s := m.status[name]
	if s == nil {
		s = &bridgeStatus{}
		m.status[name] = s
	}
	if s.State != state || s.Detail != detail {
		s.Since = time.Now()
	}
	s.State, s.Detail = state, detail
}

func (m *manager) update(name string, f func(*bridgeStatus)) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if s := m.status[name]; s != nil {
		f(s)
	}
}

func (m *manager) messageSent(app string, newest time.Time) {
	now := time.Now()
	m.update(app, func(s *bridgeStatus) { s.LastMessage = &now })
	m.mu.Lock()
	defer m.mu.Unlock()
	if newest.After(m.delivered[app]) {
		m.delivered[app] = newest
		_ = saveJSON(bookmarkPath(), m.delivered)
	}
}

func (m *manager) snapshot() map[string]bridgeStatus {
	m.mu.Lock()
	defer m.mu.Unlock()
	out := map[string]bridgeStatus{}
	for k, v := range m.status {
		c := *v
		if v.Pairing != nil {
			p := *v.Pairing
			c.Pairing = &p
		}
		out[k] = c
	}
	return out
}

// supervisor runs one bridge whenever it's set up, and restarts it on request (re-pair, new cookies).
type supervisor struct {
	name   string
	ready  func() (bool, string, string) // set up?; otherwise the state and detail to show
	run    func(ctx context.Context)     // returns on a fatal error (after setting the status) or when ctx ends
	wake   chan struct{}
	mu     sync.Mutex
	cancel context.CancelFunc
}

func (m *manager) add(s *supervisor) {
	s.wake = make(chan struct{}, 1)
	m.sups[s.name] = s
	m.set(s.name, "connecting", "")
	go func() {
		for m.ctx.Err() == nil {
			if ok, state, detail := s.ready(); !ok {
				m.set(s.name, state, detail)
			} else {
				runCtx, cancel := context.WithCancel(m.ctx)
				s.mu.Lock()
				s.cancel = cancel
				s.mu.Unlock()
				m.set(s.name, "connecting", "")
				s.run(runCtx)
				cancel()
			}
			select {
			case <-s.wake:
			case <-m.ctx.Done():
				return
			}
		}
	}()
}

// restart stops the bridge (if running) and starts it again with whatever is on disk now.
func (m *manager) restart(name string) {
	s := m.sups[name]
	s.mu.Lock()
	if s.cancel != nil {
		s.cancel()
	}
	s.mu.Unlock()
	select {
	case s.wake <- struct{}{}:
	default:
	}
}

// ---- local control API (127.0.0.1 only, key in bridge-key.txt, which only Delta's account can read) ----

const controlAddr = "127.0.0.1:5190"

func controlKey() (string, error) {
	path := filepath.Join(bridgeDir, "bridge-key.txt")
	if raw, err := os.ReadFile(path); err == nil && len(strings.TrimSpace(string(raw))) >= 32 {
		return strings.TrimSpace(string(raw)), nil
	}
	b := make([]byte, 32)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	key := hex.EncodeToString(b)
	return key, os.WriteFile(path, []byte(key), 0o600)
}

func (m *manager) serveControl() {
	key, err := controlKey()
	if err != nil {
		m.log.Error().Err(err).Msg("No control key; the app can't manage the bridges")
		return
	}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /status", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, m.snapshot())
	})
	mux.HandleFunc("POST /gmessages/pair", func(w http.ResponseWriter, r *http.Request) {
		m.startGMessagesPairing()
		writeJSON(w, http.StatusAccepted, m.snapshot()["gmessages"])
	})
	// Import Google Messages history (?days=N, up to 60): stored by Delta as context; only the
	// last 48 hours can create loops.
	mux.HandleFunc("POST /gmessages/import", func(w http.ResponseWriter, r *http.Request) {
		days, _ := strconv.Atoi(r.URL.Query().Get("days"))
		days = max(1, min(days, 60))
		m.mu.Lock()
		importer := m.gmImport
		m.mu.Unlock()
		if importer == nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": "Google Messages isn't connected right now"})
			return
		}
		go importer(time.Now().AddDate(0, 0, -days))
		writeJSON(w, http.StatusAccepted, map[string]any{"importingDays": days})
	})
	mux.HandleFunc("POST /messenger/cookies", func(w http.ResponseWriter, r *http.Request) {
		var body map[string]string
		if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 64<<10)).Decode(&body); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "expected a JSON object of cookies"})
			return
		}
		ctx, cancel := context.WithTimeout(r.Context(), 2*time.Minute)
		defer cancel()
		account, err := m.messengerNewCookies(ctx, body)
		if err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": err.Error()})
			return
		}
		writeJSON(w, http.StatusOK, map[string]string{"account": account})
	})
	m.servePull(mux)
	m.serveSend(mux)
	handler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if subtle.ConstantTimeCompare([]byte(r.Header.Get("X-Bridge-Key")), []byte(key)) != 1 {
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		mux.ServeHTTP(w, r)
	})
	ln, err := net.Listen("tcp", controlAddr)
	if err != nil {
		m.log.Error().Err(err).Msg("Control API unavailable")
		return
	}
	srv := &http.Server{Handler: handler, ReadHeaderTimeout: 10 * time.Second}
	go func() { <-m.ctx.Done(); _ = srv.Close() }()
	if err := srv.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
		m.log.Error().Err(err).Msg("Control API stopped")
	}
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(v)
}

type sendRequest struct {
	Channel string `json:"channel"`
	To      string `json:"to"`
	Text    string `json:"text"`
}

// serveSend registers POST /send for authenticated outbound messaging over a live bridge session.
func (m *manager) serveSend(mux *http.ServeMux) {
	mux.HandleFunc("POST /send", func(w http.ResponseWriter, r *http.Request) {
		var req sendRequest
		if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 32<<10)).Decode(&req); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "expected JSON {channel, to, text}"})
			return
		}
		req.Channel = strings.TrimSpace(strings.ToLower(req.Channel))
		req.To = strings.TrimSpace(req.To)
		req.Text = strings.TrimSpace(req.Text)
		if req.Channel == "" {
			req.Channel = "gmessages"
		}
		if req.To == "" || req.Text == "" {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "to and text are required"})
			return
		}
		m.mu.Lock()
		sender := m.senders[req.Channel]
		m.mu.Unlock()
		if sender == nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": req.Channel + " is not connected for sending"})
			return
		}
		ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
		defer cancel()
		if err := sender(ctx, req.To, req.Text); err != nil {
			// Out of time isn't refused: it may have gone. Delta then doesn't send it another way.
			if ctx.Err() != nil {
				writeJSON(w, http.StatusGatewayTimeout, map[string]string{"error": err.Error()})
				return
			}
			writeJSON(w, http.StatusBadGateway, map[string]string{"error": err.Error()})
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "channel": req.Channel, "to": req.To})
	})
}
