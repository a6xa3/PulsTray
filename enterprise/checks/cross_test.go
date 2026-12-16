package main

import (
	"os"
	"strings"
	"testing"
	"time"
)

func TestCSharpWire(t *testing.T) {
	now := time.Date(2030, 1, 1, 0, 0, 0, 0, time.UTC)
	for level, kind := range []string{"ok", "warn", "crit"} {
		data, err := os.ReadFile(kind + ".json")
		if err != nil {
			t.Fatal(err)
		}
		h, err := parse(data, now)
		if err != nil || h.Level != level {
			t.Fatalf("invalid C# report for %s", kind)
		}
		status, msg := h.summary()
		expected := []string{"up", "up", "down"}[level]
		if status != expected || !strings.HasPrefix(msg, strings.ToUpper(kind)+" ") {
			t.Fatalf("unexpected Kuma status for %s", kind)
		}
		// The second report carries a workplace warning too.
		if !strings.HasSuffix(msg, []string{"| sync 1 av 1d upd 12d", "| sync 1 av 1d upd 52d", "| sync 1 av 1d upd 92d"}[level]) ||
			strings.Contains(msg, "updates") != (level > 0) {
			t.Fatalf("workplace state lost for %s: %s", kind, msg)
		}
		t.Log(status, msg)
	}
}
