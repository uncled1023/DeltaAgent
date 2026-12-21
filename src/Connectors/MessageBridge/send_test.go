package main

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"

	"github.com/rs/zerolog"
)

func TestControlSendEndpointDispatchesAndValidates(t *testing.T) {
	bridgeDir = t.TempDir()
	mgr := newManager(context.Background(), zerolog.Nop())
	mux := http.NewServeMux()
	mgr.serveSend(mux)

	post := func(body any) *httptest.ResponseRecorder {
		raw, _ := json.Marshal(body)
		req := httptest.NewRequest(http.MethodPost, "/send", bytes.NewReader(raw))
		rec := httptest.NewRecorder()
		mux.ServeHTTP(rec, req)
		return rec
	}

	// Missing fields -> 400
	if rec := post(map[string]string{"channel": "gmessages", "to": ""}); rec.Code != http.StatusBadRequest {
		t.Fatalf("expected 400 for missing fields, got %d", rec.Code)
	}

	// Disconnected channel -> 409
	if rec := post(map[string]string{"channel": "gmessages", "to": "conv-1", "text": "On my way"}); rec.Code != http.StatusConflict {
		t.Fatalf("expected 409 when disconnected, got %d", rec.Code)
	}

	// Connected channel -> 200 and delivers exact recipient + text
	var gotTo, gotText string
	mgr.setSender("gmessages", func(_ context.Context, to, text string) error {
		gotTo, gotText = to, text
		return nil
	})
	rec := post(map[string]string{"channel": "gmessages", "to": "conv-1", "text": "Flight delayed 45m"})
	if rec.Code != http.StatusOK {
		t.Fatalf("expected 200, got %d: %s", rec.Code, rec.Body.String())
	}
	if gotTo != "conv-1" || gotText != "Flight delayed 45m" {
		t.Fatalf("unexpected delivery: to=%q text=%q", gotTo, gotText)
	}
}
