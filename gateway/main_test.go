package main

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestWire(t *testing.T) {
	const payload = `{"schema":1,"sentAt":1893456000,"level":0,"cpuPct":51.4,"memoryPct":69,"diskCount":2,"smartCount":2,"minFreePct":27.4,"maxDiskC":51,"maxWearPct":3,"issues":[],"agentVersion":"1.3.0"}`
	now := time.Unix(1893456000, 0)
	h, err := parse([]byte(payload), now)
	if err != nil {
		t.Fatal("valid snapshot rejected")
	}
	status, msg := h.summary()
	if status != "up" || !strings.Contains(msg, "OK") || !strings.Contains(msg, "27.4%") || !strings.Contains(msg, "SMART 2/2") {
		t.Fatal("summary mismatch")
	}
	for _, pair := range [][2]string{
		{`"schema":1`, `"schema":1,"schema":1`}, {`"schema":1`, `"schema":null`},
		{`"level":0`, `"level":1`}, {`"sentAt":1893456000`, `"sentAt":1893456121`},
		{`"sentAt":1893456000`, `"sentAt":1893455879`}, {`"cpuPct":51.4`, `"cpuPct":101`},
		{`"memoryPct":69`, `"memoryPct":-5`}, {`"maxWearPct":3`, `"maxWearPct":256`},
		{`"maxDiskC":51`, `"maxDiskC":151`}, {`"smartCount":2`, `"smartCount":3`},
		{`"issues":[]`, `"issues":null`}, {`"issues":[]`, `"issues":[],"id":"another"`},
		{`"issues":[]`, `"issues":[],"url":"https://example.invalid"`}, {`"issues":[]`, `"issues":[],"username":"example"`},
		{`"maxDiskC":51,`, ""}, {`"agentVersion":"1.3.0"`, `"agentVersion":"latest"`},
	} {
		body := strings.Replace(payload, pair[0], pair[1], 1)
		if _, err := parse([]byte(body), now); err == nil {
			t.Errorf("accepted invalid field %s", pair[0])
		}
	}
	partial := strings.NewReplacer(`"level":0`, `"level":1`, `"issues":[]`, `"issues":["partial"]`, `"maxDiskC":51`, `"maxDiskC":null`).Replace(payload)
	h, err = parse([]byte(partial), now)
	if err != nil {
		t.Fatal("partial rejected")
	}
	status, msg = h.summary()
	if status != "up" || !strings.Contains(msg, "WARN partial") || !strings.Contains(msg, "max -") {
		t.Fatal("missing values")
	}
	for _, v := range []string{"not-an-issue", "partial\",\"partial", "stale", "media", "nvme", "spare"} {
		if _, err := parse([]byte(strings.Replace(partial, "partial", v, 1)), now); err == nil {
			t.Error("wrong issue level")
		}
	}
	for _, v := range []string{"stale", "media", "nvme", "spare"} {
		b := strings.Replace(strings.Replace(partial, "partial", v, 1), `"level":1`, `"level":2`, 1)
		h, err = parse([]byte(b), now)
		status, msg = h.summary()
		if err != nil || status != "down" || !strings.Contains(msg, v) {
			t.Error("critical state lost")
		}
	}
}

// Agents since 1.4 add the state of the workplace. All three fields or none: 1.3 stays valid.
func TestWorkplace(t *testing.T) {
	now := time.Unix(1893456000, 0)
	base := `{"schema":1,"sentAt":1893456000,"level":%d,"cpuPct":51.4,"memoryPct":69,"diskCount":2,"smartCount":2,"minFreePct":27.4,"maxDiskC":51,"maxWearPct":3,"issues":[%s],"agentVersion":"1.4.0"%s}`
	for _, c := range []struct {
		level               int
		issues, extra, want string
	}{
		{0, ``, ``, "up OK | CPU 51.4% RAM 69.0% free 27.4% max 51C wear 3% SMART 2/2"},
		{0, ``, `,"syncWaiting":0,"avAgeDays":0,"updateAgeDays":12`, "up OK | CPU 51.4% RAM 69.0% free 27.4% max 51C wear 3% SMART 2/2 | sync 0 av 0d upd 12d"},
		{1, `"bitlocker","reboot"`, `,"syncWaiting":null,"avAgeDays":null,"updateAgeDays":null`, "up WARN bitlocker,reboot | CPU 51.4% RAM 69.0% free 27.4% max 51C wear 3% SMART 2/2 | sync - av - upd -"},
		{2, `"antivirus","syncstall"`, `,"syncWaiting":60000,"avAgeDays":4,"updateAgeDays":400`, "down CRIT antivirus,syncstall | CPU 51.4% RAM 69.0% free 27.4% max 51C wear 3% SMART 2/2 | sync 60000 av 4d upd 400d"},
	} {
		h, err := parse([]byte(fmt.Sprintf(base, c.level, c.issues, c.extra)), now)
		if err != nil {
			t.Errorf("rejected %q %q", c.issues, c.extra)
			continue
		}
		if status, msg := h.summary(); status+" "+msg != c.want {
			t.Errorf("got  %s %s\nwant %s", status, msg, c.want)
		}
	}
	for _, code := range []string{"onedrive", "syncqueue", "signatures", "updates", "intune"} {
		if _, err := parse([]byte(fmt.Sprintf(base, 1, `"`+code+`"`, "")), now); err != nil {
			t.Errorf("rejected code %s", code)
		}
	}
	for _, c := range []struct {
		level         int
		issues, extra string
	}{
		{0, ``, `,"syncWaiting":0`}, {0, ``, `,"syncWaiting":0,"avAgeDays":0`},
		{0, ``, `,"syncWaiting":-1,"avAgeDays":0,"updateAgeDays":0`}, {0, ``, `,"syncWaiting":0,"avAgeDays":100001,"updateAgeDays":0`},
		{0, ``, `,"syncWaiting":0,"avAgeDays":0,"updateAgeDays":1.5`}, {0, ``, `,"syncWaiting":"C:","avAgeDays":0,"updateAgeDays":0`},
		{1, `"syncstall"`, ``}, {1, `"antivirus"`, ``},
	} {
		if _, err := parse([]byte(fmt.Sprintf(base, c.level, c.issues, c.extra)), now); err == nil {
			t.Errorf("accepted %d %q %q", c.level, c.issues, c.extra)
		}
	}
}

func TestWearLimit(t *testing.T) {
	gw := &gateway{wearLimit: 60}
	for _, c := range []struct {
		wear, level int
		issues      []string
		want        string
	}{
		{60, 0, nil, "up OK |"},
		{61, 0, nil, "down CRIT wear |"},
		{61, 1, []string{"partial"}, "down CRIT partial,wear |"},
		{95, 1, []string{"wear"}, "down CRIT wear |"},
	} {
		h := heartbeat{Level: c.level, Issues: c.issues, Wear: &c.wear}
		gw.limit(&h)
		if status, msg := h.summary(); !strings.HasPrefix(status+" "+msg, c.want) {
			t.Errorf("wear %d: got %s %s, want %s", c.wear, status, msg, c.want)
		}
	}
	unknown, worn := heartbeat{}, 100
	gw.limit(&unknown)
	off := heartbeat{Wear: &worn}
	(&gateway{}).limit(&off)
	if unknown.Level != 0 || off.Level != 0 {
		t.Error("unknown wear or no limit must not change the level")
	}
}

func TestRouteValidation(t *testing.T) {
	testToken := fmt.Sprintf("%032d", 8)
	t.Setenv("PULS_FOO_TOKEN", testToken)
	e := enrollment{ID: "11111111-1111-4111-8111-111111111111", TokenEnv: "PULS_FOO_TOKEN"}
	c := config{Kuma: "https://kuma.example.org", Devices: []enrollment{e}}
	if _, err := newGateway(c); err != nil {
		t.Fatal("valid config rejected")
	}
	for _, limit := range []int{-1, 100} {
		other := c
		other.WearLimit = limit
		if _, e := newGateway(other); e == nil {
			t.Errorf("wear limit %d accepted", limit)
		}
	}
	for _, origin := range []string{"http://kuma.example.org", "https://name@kuma.example.org", "https://kuma.example.org/", "https://kuma.example.org?data=value", "https://kuma.example.org/api/push"} {
		other := c
		other.Kuma = origin
		if _, e := newGateway(other); e == nil {
			t.Error("invalid origin")
		}
	}
	file := filepath.Join(t.TempDir(), "token")
	if err := os.WriteFile(file, []byte(testToken+"\n"), 0600); err != nil {
		t.Fatal("temporary file")
	}
	second := enrollment{ID: "22222222-2222-4222-8222-222222222222", TokenFile: file}
	c.Devices = []enrollment{second}
	if _, err := newGateway(c); err != nil {
		t.Fatal("valid token file rejected")
	}
	c.Devices = []enrollment{e, second}
	if _, err := newGateway(c); err == nil {
		t.Fatal("one token must not represent multiple devices")
	}
	c.Devices = []enrollment{e, e}
	if _, err := newGateway(c); err == nil {
		t.Fatal("duplicate device")
	}
	t.Setenv("PULS_FOO_TOKEN", "../invalid")
	c.Devices = []enrollment{e}
	if _, err := newGateway(c); err == nil {
		t.Fatal("invalid secret accepted")
	}
}
