// delta-bridge connects Delta to Google Messages (SMS + RCS, as a paired "Messages for web"
// device) and Facebook Messenger (including end-to-end encrypted chats, as a linked device), and
// forwards every message, incoming and outgoing, to Delta's POST /api/texts. Delta turns them
// into open loops (texts.cs). It runs as the "DeltaBridge" Windows service.
//
// Built on the libraries behind the mautrix bridges (libgm, messagix, whatsmeow). Those are
// unofficial: Google or Meta can break them, and they need session cookies the user saves to
// files in the bridge folder of Delta's, <Delta's folder>\bridge (never committed, never logged).
//
//	delta-bridge pair-gmessages   one-time: pair with Google Messages (tap the emoji on the phone)
//	delta-bridge login-messenger  one-time: check the Messenger cookies and register the device
//	delta-bridge run              run in the console (the service does the same)
package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/signal"
	"path/filepath"

	"github.com/rs/zerolog"
	"golang.org/x/sys/windows/svc"
)

const serviceName = "DeltaBridge"

var (
	dataDir   = deltaDataDir()
	bridgeDir = filepath.Join(dataDir, "bridge")
)

// deltaDataDir is Delta's folder as Delta's own appsettings.json names it (Delta:DataDirectory), in the app folder beside
// this one (<apps>\bridge → <apps>\app), so the bridge keeps its files wherever Delta keeps its own; else Delta's default,
// ProgramData\Delta.
func deltaDataDir() string {
	fallback := filepath.Join(os.Getenv("ProgramData"), "Delta")
	exe, err := os.Executable()
	if err != nil {
		return fallback
	}
	raw, err := os.ReadFile(filepath.Join(filepath.Dir(filepath.Dir(exe)), "app", "appsettings.json"))
	if err != nil {
		return fallback
	}
	var settings struct {
		Delta struct{ DataDirectory string }
	}
	raw = bytes.TrimPrefix(raw, []byte("\xef\xbb\xbf")) // a BOM, as Windows tools may write
	if json.Unmarshal(raw, &settings) != nil || settings.Delta.DataDirectory == "" {
		return fallback
	}
	return settings.Delta.DataDirectory
}

func main() {
	prepareBridgeDir()
	if isService, err := svc.IsWindowsService(); err == nil && isService {
		log := newLogger(false)
		if err := svc.Run(serviceName, &service{log: log}); err != nil {
			log.Error().Err(err).Msg("Service failed")
		}
		return
	}

	if len(os.Args) < 2 {
		fmt.Println("usage: delta-bridge pair-gmessages | login-messenger | run")
		os.Exit(2)
	}
	log := newLogger(true)
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	_ = os.MkdirAll(bridgeDir, 0o700)

	var err error
	switch os.Args[1] {
	case "pair-gmessages":
		err = pairGMessages(ctx, log)
	case "login-messenger":
		err = loginMessenger(ctx, log)
	case "run":
		runAll(ctx, log)
	default:
		err = fmt.Errorf("unknown command %q", os.Args[1])
	}
	if err != nil {
		log.Error().Err(err).Msg("Failed")
		os.Exit(1)
	}
}

// runAll supervises both bridges (each runs once it's set up) and serves the local control API
// Delta uses for the app's Settings → Message bridges, until ctx ends.
func runAll(ctx context.Context, log zerolog.Logger) {
	m := newManager(ctx, log)
	gmLog := log.With().Str("bridge", "gmessages").Logger()
	m.add(&supervisor{
		name: "gmessages",
		ready: func() (bool, string, string) {
			if fileExists(gmSessionPath()) {
				return true, "", ""
			}
			return false, "needsPairing", "Not paired"
		},
		run: func(ctx context.Context) { runGMessages(ctx, gmLog, m) },
	})
	msLog := log.With().Str("bridge", "messenger").Logger()
	m.add(&supervisor{
		name: "messenger",
		ready: func() (bool, string, string) {
			if fileExists(messengerCookiesPath()) && fileExists(messengerStatePath()) {
				return true, "", ""
			}
			return false, "needsLogin", "Not logged in"
		},
		run: func(ctx context.Context) { runMessenger(ctx, msLog, m) },
	})
	m.serveControl() // returns when ctx ends
	<-ctx.Done()
}

type service struct{ log zerolog.Logger }

func (s *service) Execute(_ []string, requests <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	status <- svc.Status{State: svc.StartPending}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan struct{})
	go func() { runAll(ctx, s.log); close(done) }()
	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}
	for req := range requests {
		switch req.Cmd {
		case svc.Interrogate:
			status <- req.CurrentStatus
		case svc.Stop, svc.Shutdown:
			status <- svc.Status{State: svc.StopPending}
			cancel()
			<-done
			return false, 0
		}
	}
	return false, 0
}

// newLogger logs to bridge.log (truncated when it passes 10 MB) and, interactively, the console.
func newLogger(console bool) zerolog.Logger {
	_ = os.MkdirAll(bridgeDir, 0o700)
	path := filepath.Join(bridgeDir, "bridge.log")
	if info, err := os.Stat(path); err == nil && info.Size() > 10<<20 {
		_ = os.Rename(path, path+".old")
	}
	var writers []io.Writer
	if f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600); err == nil {
		writers = append(writers, f)
	}
	if console {
		writers = append(writers, zerolog.ConsoleWriter{Out: os.Stdout, TimeFormat: "15:04:05"})
	}
	return zerolog.New(zerolog.MultiLevelWriter(writers...)).Level(zerolog.InfoLevel).With().Timestamp().Logger()
}

func fileExists(path string) bool {
	_, err := os.Stat(path)
	return err == nil
}
