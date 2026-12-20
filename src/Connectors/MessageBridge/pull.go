package main

import (
	"encoding/json"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"sync"
	"time"

	"github.com/rs/zerolog"
)

// Pull mode (docs/orchestrator.md, "Connectors"): a workspace on this machine claims the bridge as one of its connectors
// and fetches the messages itself, instead of the bridge posting them to Delta. The workspace only ever connects outward
// (to Delta, and here), and Delta never sees the messages. Unclaimed, the bridge posts to Delta as before.
//
// Messages wait in outbox.json, numbered, until the workspace says it has them (ack); only then do they count as delivered
// (the status and the catch-up bookmark). Released, whatever is still waiting goes to Delta.

const maxWaiting = 5000

var ownerName = regexp.MustCompile(`^[a-z][a-z0-9-]{0,31}$`)

type pulled struct {
	Seq   int64     `json:"seq"`
	Batch textBatch `json:"batch"`
}

type outboxState struct {
	Owner string   `json:"owner"`
	Next  int64    `json:"next"`
	Items []pulled `json:"items"`
}

type outbox struct {
	log zerolog.Logger
	mu  sync.Mutex
	s   outboxState
}

func outboxPath() string { return filepath.Join(bridgeDir, "outbox.json") }

func newOutbox(log zerolog.Logger) *outbox {
	o := &outbox{log: log, s: outboxState{Next: 1}}
	if raw, err := os.ReadFile(outboxPath()); err == nil {
		_ = json.Unmarshal(raw, &o.s)
	}
	if o.s.Next < 1 {
		o.s.Next = 1
	}
	return o
}

// owner: the workspace that claimed the bridge, or "" (Delta).
func (o *outbox) owner() string {
	o.mu.Lock()
	defer o.mu.Unlock()
	return o.s.Owner
}

func (o *outbox) save() {
	if err := saveJSON(outboxPath(), o.s); err != nil {
		o.log.Warn().Err(err).Msg("Couldn't save the outbox")
	}
}

// add keeps a batch for the workspace; false if no workspace has the bridge (then it goes to Delta).
func (o *outbox) add(b textBatch) bool {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.s.Owner == "" {
		return false
	}
	if len(o.s.Items) >= maxWaiting {
		o.log.Warn().Str("owner", o.s.Owner).Msg("The workspace hasn't fetched messages in a long time; dropping the oldest")
		o.s.Items = o.s.Items[1:]
	}
	o.s.Items = append(o.s.Items, pulled{Seq: o.s.Next, Batch: b})
	o.s.Next++
	o.save()
	return true
}

func (o *outbox) claim(owner string) error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.s.Owner != "" && o.s.Owner != owner {
		return errors.New("the " + o.s.Owner + " workspace has this bridge: remove it there first")
	}
	o.s.Owner = owner
	o.save()
	return nil
}

// release gives the bridge back to Delta, with whatever is still waiting.
func (o *outbox) release(owner string) ([]textBatch, error) {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.s.Owner != owner {
		return nil, errors.New("this bridge isn't the " + owner + " workspace's")
	}
	left := make([]textBatch, 0, len(o.s.Items))
	for _, p := range o.s.Items {
		left = append(left, p.Batch)
	}
	o.s.Owner, o.s.Items = "", nil
	o.save()
	return left, nil
}

func (o *outbox) pull(owner string, after int64, most int) ([]pulled, error) {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.s.Owner != owner {
		return nil, errors.New("this bridge isn't the " + owner + " workspace's")
	}
	out := []pulled{}
	for _, p := range o.s.Items {
		if p.Seq > after && len(out) < most {
			out = append(out, p)
		}
	}
	return out, nil
}

// ack drops what the workspace has (up to seq) and returns it, to count as delivered.
func (o *outbox) ack(owner string, seq int64) ([]textBatch, error) {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.s.Owner != owner {
		return nil, errors.New("this bridge isn't the " + owner + " workspace's")
	}
	var done []textBatch
	keep := o.s.Items[:0]
	for _, p := range o.s.Items {
		if p.Seq <= seq {
			done = append(done, p.Batch)
		} else {
			keep = append(keep, p)
		}
	}
	o.s.Items = keep
	o.save()
	return done, nil
}

func (o *outbox) waiting() int {
	o.mu.Lock()
	defer o.mu.Unlock()
	return len(o.s.Items)
}

func newest(b textBatch) time.Time {
	var t time.Time
	for _, m := range b.Messages {
		if m.Time.After(t) {
			t = m.Time
		}
	}
	return t
}

// The control API's pull-mode endpoints (behind its key, like the rest).
func (m *manager) servePull(mux *http.ServeMux) {
	box := m.delta.box
	owner := func(w http.ResponseWriter, name string) bool {
		if !ownerName.MatchString(name) {
			writeJSON(w, http.StatusBadRequest, map[string]string{"error": "a workspace's name"})
			return false
		}
		return true
	}
	mux.HandleFunc("GET /consumer", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, map[string]any{"owner": box.owner(), "waiting": box.waiting()})
	})
	mux.HandleFunc("POST /claim", func(w http.ResponseWriter, r *http.Request) {
		var body struct{ Owner string }
		_ = json.NewDecoder(http.MaxBytesReader(w, r.Body, 4<<10)).Decode(&body)
		if !owner(w, body.Owner) {
			return
		}
		if err := box.claim(body.Owner); err != nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": err.Error()})
			return
		}
		m.log.Info().Str("owner", body.Owner).Msg("A workspace has the bridge now")
		writeJSON(w, http.StatusOK, map[string]any{"owner": body.Owner})
	})
	mux.HandleFunc("POST /release", func(w http.ResponseWriter, r *http.Request) {
		var body struct{ Owner string }
		_ = json.NewDecoder(http.MaxBytesReader(w, r.Body, 4<<10)).Decode(&body)
		left, err := box.release(body.Owner)
		if err != nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": err.Error()})
			return
		}
		for _, b := range left {
			m.delta.Send(b)
		}
		m.log.Info().Str("owner", body.Owner).Int("handedToDelta", len(left)).Msg("The bridge is Delta's again")
		writeJSON(w, http.StatusOK, map[string]any{"owner": ""})
	})
	mux.HandleFunc("GET /pull", func(w http.ResponseWriter, r *http.Request) {
		after, _ := strconv.ParseInt(r.URL.Query().Get("after"), 10, 64)
		items, err := box.pull(r.URL.Query().Get("owner"), after, 200)
		if err != nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": err.Error()})
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"items": items})
	})
	mux.HandleFunc("POST /ack", func(w http.ResponseWriter, r *http.Request) {
		var body struct {
			Owner string
			Seq   int64
		}
		_ = json.NewDecoder(http.MaxBytesReader(w, r.Body, 4<<10)).Decode(&body)
		done, err := box.ack(body.Owner, body.Seq)
		if err != nil {
			writeJSON(w, http.StatusConflict, map[string]string{"error": err.Error()})
			return
		}
		for _, b := range done {
			m.messageSent(b.App, newest(b))
		}
		writeJSON(w, http.StatusOK, map[string]any{"done": len(done)})
	})
}
