package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"strings"
	"time"

	"github.com/rs/zerolog"
)

// textIn / textBatch match Delta's TextIn / TextBatch (Texts.cs).
type textIn struct {
	Sender  string    `json:"sender,omitempty"`
	FromMe  bool      `json:"fromMe"`
	Text    string    `json:"text"`
	Time    time.Time `json:"time"`
	Address string    `json:"address,omitempty"` // sender's phone number, when known
}

type textBatch struct {
	App          string   `json:"app"`
	Conversation string   `json:"conversation"`
	IsGroup      bool     `json:"isGroup"`
	Kind         string   `json:"kind"`
	Messages     []textIn `json:"messages"`
	Participants []string `json:"participants,omitempty"` // the other people's numbers: lets Delta reconcile threads
	ThreadRef    string   `json:"threadRef,omitempty"`    // the app's own id for the chat (Messenger), so the phone can open it
}

// deltaClient posts to Delta on this machine. It authenticates with the key the bridge shares with Delta
// (bridge_key.txt, the same one Delta uses for the control API), which only lets it hand over messages.
type deltaClient struct {
	log       zerolog.Logger
	http      *http.Client
	queue     chan textBatch
	delivered func(app string, newest time.Time) // status ("last message") and the catch-up bookmark
	box       *outbox                            // while a workspace has the bridge, messages wait here for it (pull.go)
}

func newDeltaClient(log zerolog.Logger, delivered func(app string, newest time.Time)) *deltaClient {
	d := &deltaClient{log: log, http: &http.Client{Timeout: 30 * time.Second}, queue: make(chan textBatch, 1000), delivered: delivered,
		box: newOutbox(log)}
	go d.loop()
	return d
}

// Send queues a message; a background loop delivers in order and retries while Delta is down.
func (d *deltaClient) Send(b textBatch) {
	if strings.TrimSpace(b.Conversation) == "" || len(b.Messages) == 0 {
		return
	}
	select {
	case d.queue <- b:
	default:
		d.log.Warn().Msg("Delta queue full; dropping a message")
	}
}

func (d *deltaClient) loop() {
	for b := range d.queue {
		for delay := 5 * time.Second; ; delay = min(delay*2, 5*time.Minute) {
			if d.box.add(b) {
				break // a workspace has the bridge: it fetches this itself (delivered once it says it has it)
			}
			if err := d.post(b); err == nil {
				if d.delivered != nil {
					var newest time.Time
					for _, m := range b.Messages {
						if m.Time.After(newest) {
							newest = m.Time
						}
					}
					d.delivered(b.App, newest)
				}
				break
			} else {
				d.log.Warn().Err(err).Dur("retryIn", delay).Msg("Couldn't pass a message to Delta")
			}
			time.Sleep(delay)
		}
	}
}

func (d *deltaClient) post(b textBatch) error {
	key, err := controlKey()
	if err != nil {
		return err
	}
	body, _ := json.Marshal(b)
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	req, _ := http.NewRequestWithContext(ctx, http.MethodPost, "http://localhost:5180/api/texts", bytes.NewReader(body))
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("X-Bridge-Key", key)
	resp, err := d.http.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("HTTP %d", resp.StatusCode)
	}
	return nil
}
