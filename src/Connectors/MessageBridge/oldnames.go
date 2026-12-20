package main

import (
	"os"
	"path/filepath"
)

// renamed: the bridge's files it named in snake case before, and their names now. Moved once, when it starts; one already
// under its new name is left where it is.
var renamed = [][2]string{
	{"bridge_key.txt", "bridge-key.txt"},
	{"gmessages_cookies.json", "gmessages-cookies.json"},
	{"gmessages_session.json", "gmessages-session.json"},
	{"messenger_cookies.json", "messenger-cookies.json"},
	{"messenger_session.json", "messenger-session.json"},
	{"messenger_state.json", "messenger-state.json"},
	{"messenger_e2ee.db", "messenger-e2ee.db"},
	{"messenger_e2ee.db-wal", "messenger-e2ee.db-wal"},
	{"messenger_e2ee.db-shm", "messenger-e2ee.db-shm"},
}

// prepareBridgeDir makes the bridge's folder and moves what it named before to its names now.
func prepareBridgeDir() {
	_ = os.MkdirAll(bridgeDir, 0o700)
	for _, r := range renamed {
		from, to := filepath.Join(bridgeDir, r[0]), filepath.Join(bridgeDir, r[1])
		if _, err := os.Stat(to); err == nil {
			continue
		}
		if _, err := os.Stat(from); err == nil {
			_ = os.Rename(from, to)
		}
	}
}
