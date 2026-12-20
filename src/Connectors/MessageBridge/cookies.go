package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

// loadCookies reads a cookie file the user saved. Accepted formats:
//   - an object: {"SID": "...", "HSID": "..."}
//   - a browser-extension export (Cookie-Editor, EditThisCookie): [{"name": "...", "value": "...", "domain": "..."}]
//
// Only the wanted names are kept. When a name appears for several domains, the one whose domain
// contains preferDomain wins (Google's OSID is per-site; Messages needs messages.google.com's).
func loadCookies(path string, wanted []string, preferDomain string) (map[string]string, error) {
	raw, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	want := map[string]bool{}
	for _, w := range wanted {
		want[w] = true
	}
	out := map[string]string{}

	var obj map[string]string
	if json.Unmarshal(raw, &obj) == nil {
		for k, v := range obj {
			if want[k] {
				out[k] = strings.TrimSpace(v)
			}
		}
		return out, nil
	}
	var list []struct {
		Name   string `json:"name"`
		Value  string `json:"value"`
		Domain string `json:"domain"`
	}
	if err := json.Unmarshal(raw, &list); err != nil {
		return nil, fmt.Errorf("%s isn't a cookie export I understand (expected a JSON object or array): %w", path, err)
	}
	preferred := map[string]bool{}
	for _, c := range list {
		if !want[c.Name] || c.Value == "" {
			continue
		}
		isPreferred := preferDomain != "" && strings.Contains(c.Domain, preferDomain)
		if _, have := out[c.Name]; !have || (isPreferred && !preferred[c.Name]) {
			out[c.Name] = strings.TrimSpace(c.Value)
			preferred[c.Name] = isPreferred
		}
	}
	return out, nil
}

// errText keeps status details short (no request dumps).
func errText(err error) string {
	if err == nil {
		return ""
	}
	s := err.Error()
	if len(s) > 160 {
		s = s[:160] + "…"
	}
	return s
}

func missing(have map[string]string, required []string) []string {
	var m []string
	for _, r := range required {
		if have[r] == "" {
			m = append(m, r)
		}
	}
	return m
}
