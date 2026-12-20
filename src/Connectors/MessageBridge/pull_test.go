package main

import (
	"testing"
	"time"

	"github.com/rs/zerolog"
)

// A workspace claims the bridge, fetches what waits, and acknowledges it; another can't take it meanwhile; released, what
// still waits goes back to Delta. It all survives a restart (outbox.json).
func TestOutboxHoldsMessagesForTheWorkspaceThatHasTheBridge(t *testing.T) {
	bridgeDir = t.TempDir()
	box := newOutbox(zerolog.Nop())
	msg := func(text string) textBatch {
		return textBatch{App: "gmessages", Conversation: "Pat", Kind: "text", Messages: []textIn{{Text: text, Time: time.Now()}}}
	}

	if box.add(msg("unclaimed")) {
		t.Fatal("kept a message while nobody had the bridge (it goes to Delta)")
	}
	if err := box.claim("personal"); err != nil {
		t.Fatal(err)
	}
	if err := box.claim("hgc"); err == nil {
		t.Fatal("a second workspace took the bridge")
	}
	box.add(msg("one"))
	box.add(msg("two"))
	box.add(msg("three"))

	if _, err := box.pull("hgc", 0, 10); err == nil {
		t.Fatal("another workspace fetched the messages")
	}
	items, err := box.pull("personal", 0, 2)
	if err != nil || len(items) != 2 || items[0].Batch.Messages[0].Text != "one" || items[1].Seq != 2 {
		t.Fatalf("pull: %v %+v", err, items)
	}
	done, err := box.ack("personal", items[1].Seq)
	if err != nil || len(done) != 2 || box.waiting() != 1 {
		t.Fatalf("ack: %v %d done, %d waiting", err, len(done), box.waiting())
	}

	again := newOutbox(zerolog.Nop()) // restarted
	if again.owner() != "personal" || again.waiting() != 1 {
		t.Fatalf("after a restart: owner %q, %d waiting", again.owner(), again.waiting())
	}
	again.add(msg("four"))
	if items, _ := again.pull("personal", 0, 10); len(items) != 2 || items[1].Seq != 4 {
		t.Fatalf("numbers carry on after a restart: %+v", items)
	}
	left, err := again.release("personal")
	if err != nil || len(left) != 2 || again.owner() != "" || again.add(msg("five")) {
		t.Fatalf("release: %v, %d left, owner %q", err, len(left), again.owner())
	}
}
