package main

import (
	"bytes"
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"encoding/pem"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"mime"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

const maxBody = 4096

var (
	idPattern      = regexp.MustCompile("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")
	tokenPattern   = regexp.MustCompile("^[a-zA-Z0-9_-]{10,32}$")
	envPattern     = regexp.MustCompile("^PULS_[A-Z0-9_]{1,96}_TOKEN$")
	versionPattern = regexp.MustCompile("^[0-9]{1,5}[.][0-9]{1,5}[.][0-9]{1,5}$")
	invalid        = errors.New("invalid input")
)

type enrollment struct {
	ID        string `json:"id"`
	TokenEnv  string `json:"tokenEnv"`
	TokenFile string `json:"tokenFile"`
}
type config struct {
	Listen    string       `json:"listen"`
	Kuma      string       `json:"kumaOrigin"`
	Cert      string       `json:"certificateFile"`
	Key       string       `json:"privateKeyFile"`
	CA        string       `json:"clientCaFile"`
	WearLimit int          `json:"criticalAboveWearPct"`
	Devices   []enrollment `json:"devices"`
}
type route struct {
	token        string
	mu           sync.Mutex
	busy         bool
	lastAccepted int64
	lastTry      time.Time
}
type gateway struct {
	routes    map[string]*route
	origin    string
	client    *http.Client
	wearLimit int
}
type heartbeat struct {
	Schema int      `json:"schema"`
	SentAt int64    `json:"sentAt"`
	Level  int      `json:"level"`
	CPU    *float64 `json:"cpuPct"`
	Memory *float64 `json:"memoryPct"`
	Free   *float64 `json:"minFreePct"`
	Temp   *int     `json:"maxDiskC"`
	Wear   *int     `json:"maxWearPct"`
	Disks  int      `json:"diskCount"`
	Smart  int      `json:"smartCount"`
	Issues []string `json:"issues"`
	Agent  string   `json:"agentVersion"`
	// Agents since 1.4: items OneDrive has not taken, age of antivirus signatures and of the last Windows update.
	Sync      *int `json:"syncWaiting,omitempty"`
	AvAge     *int `json:"avAgeDays,omitempty"`
	UpdateAge *int `json:"updateAgeDays,omitempty"`
	workplace bool
}

var (
	noteMu   sync.Mutex
	noteLast = map[string]time.Time{}
)

// note logs a fixed reason once a minute at most: the port is public. No address, identity, token or payload.
func note(reason string) {
	noteMu.Lock()
	defer noteMu.Unlock()
	if now := time.Now(); now.Sub(noteLast[reason]) >= time.Minute {
		noteLast[reason] = now
		log.Print(reason)
	}
}

// handshakes maps net/http handshake errors to fixed reasons. The original lines carry peer addresses.
type handshakes struct{}

func (handshakes) Write(line []byte) (int, error) {
	text := string(line)
	switch {
	case !strings.Contains(text, "TLS handshake error"):
	case strings.Contains(text, "didn't provide a certificate"):
		note("TLS: client sent no certificate")
	// First: the client's alert about the gateway certificate may say "expired" too.
	case strings.Contains(text, "remote error"):
		note("TLS: client refused the gateway certificate")
	case strings.Contains(text, "failed to parse client certificate"):
		note("TLS: client certificate or its issuer cannot be parsed")
	case strings.Contains(text, "expired"):
		note("TLS: client certificate expired or not yet valid")
	case strings.Contains(text, "failed to verify certificate"):
		note("TLS: client certificate is not issued by the device CA or lacks client usage")
	}
	return len(line), nil
}

func validID(s string) bool {
	return idPattern.MatchString(s) && s != "00000000-0000-0000-0000-000000000000"
}

func newGateway(c config) (*gateway, error) {
	u, e := url.Parse(c.Kuma)
	if e != nil || u.Scheme != "https" || u.Hostname() == "" || u.User != nil || "https://"+u.Host != c.Kuma || len(c.Devices) == 0 || c.WearLimit < 0 || c.WearLimit > 99 {
		return nil, invalid
	}
	seen := map[string]bool{}
	gw := &gateway{
		origin:    c.Kuma,
		wearLimit: c.WearLimit,
		routes:    make(map[string]*route),
		client: &http.Client{
			Timeout:       6 * time.Second,
			CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
			Transport:     &http.Transport{TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12}, MaxIdleConnsPerHost: 16, IdleConnTimeout: 90 * time.Second},
		},
	}
	for _, d := range c.Devices {
		id := strings.ToLower(d.ID)
		if !validID(id) || gw.routes[id] != nil || (d.TokenEnv == "") == (d.TokenFile == "") {
			return nil, invalid
		}
		var token string
		if d.TokenEnv != "" {
			if !envPattern.MatchString(d.TokenEnv) {
				return nil, invalid
			}
			token = os.Getenv(d.TokenEnv)
		} else {
			f, err := os.Open(d.TokenFile)
			if err != nil {
				return nil, invalid
			}
			data, err := io.ReadAll(io.LimitReader(f, 128))
			f.Close()
			if err != nil || len(data) >= 128 {
				return nil, invalid
			}
			token = strings.TrimSuffix(strings.TrimSuffix(string(data), "\n"), "\r")
		}
		if !tokenPattern.MatchString(token) || seen[token] {
			return nil, invalid
		}
		seen[token] = true
		gw.routes[id] = &route{token: token}
	}
	return gw, nil
}

// Require exact field names. Neither a destination nor a device identity can be submitted by an agent.
func parse(body []byte, now time.Time) (heartbeat, error) {
	var h heartbeat
	required := map[string]bool{"schema": true, "sentAt": true, "level": true, "cpuPct": false, "memoryPct": false, "minFreePct": false,
		"maxDiskC": false, "maxWearPct": false, "diskCount": true, "smartCount": true, "issues": true, "agentVersion": true}
	optional := map[string]bool{"syncWaiting": true, "avAgeDays": true, "updateAgeDays": true}
	reader := json.NewDecoder(bytes.NewReader(body))
	if tok, err := reader.Token(); err != nil || tok != json.Delim('{') {
		return h, invalid
	}
	for reader.More() {
		key, err := reader.Token()
		name, ok := key.(string)
		nonNull, known := required[name]
		if err != nil || !ok || (!known && !optional[name]) {
			return h, invalid
		}
		delete(required, name)
		delete(optional, name)
		var value json.RawMessage
		if reader.Decode(&value) != nil || (nonNull && bytes.Equal(value, []byte("null"))) {
			return h, invalid
		}
	}
	if len(required) != 0 || (len(optional) != 0 && len(optional) != 3) || json.Unmarshal(body, &h) != nil {
		return h, invalid
	}
	h.workplace = len(optional) == 0
	for _, v := range []*int{h.Sync, h.AvAge, h.UpdateAge} {
		if v != nil && (*v < 0 || *v > 100000) {
			return h, invalid
		}
	}
	stamp := now.Unix()
	if h.Schema != 1 || h.SentAt < stamp-120 || h.SentAt > stamp+120 || h.Level < 0 || h.Level > 2 || h.Disks < 0 || h.Disks > 4096 || h.Smart < 0 || h.Smart > h.Disks || !versionPattern.MatchString(h.Agent) {
		return h, invalid
	}
	for _, v := range []*float64{h.CPU, h.Memory, h.Free} {
		if v != nil && (*v < 0 || *v > 100) {
			return h, invalid
		}
	}
	if (h.Temp != nil && (*h.Temp < -60 || *h.Temp > 150)) || (h.Wear != nil && (*h.Wear < 0 || *h.Wear > 255)) {
		return h, invalid
	}
	if (h.Level == 0) != (len(h.Issues) == 0) {
		return h, invalid
	}
	if h.Level == 0 && (h.Disks == 0 || h.Smart != h.Disks || h.Free == nil || h.CPU == nil || h.Memory == nil) {
		return h, invalid
	}
	codes := map[string]bool{}
	for _, code := range h.Issues {
		switch code {
		case "cpu", "memory", "space", "temperature", "wear", "spare", "media", "health", "nvme", "partial", "stale",
			"onedrive", "syncqueue", "syncstall", "signatures", "antivirus", "bitlocker", "updates", "reboot", "intune":
		default:
			return h, invalid
		}
		if codes[code] || ((code == "stale" || code == "media" || code == "spare" || code == "nvme" || code == "syncstall" || code == "antivirus") && h.Level != 2) {
			return h, invalid
		}
		codes[code] = true
	}
	return h, nil
}

func percent(n *float64) string {
	if n == nil {
		return "-"
	}
	return strconv.FormatFloat(*n, 'f', 1, 64) + "%"
}
func number(n *int, unit string) string {
	if n == nil {
		return "-"
	}
	return strconv.Itoa(*n) + unit
}

// limit applies the owner's wear limit on top of the one built into the agent. 0 leaves the agent's level alone.
func (gw *gateway) limit(h *heartbeat) {
	if gw.wearLimit == 0 || h.Wear == nil || *h.Wear <= gw.wearLimit {
		return
	}
	h.Level = 2
	if !slices.Contains(h.Issues, "wear") {
		h.Issues = append(h.Issues, "wear")
	}
}

func (h heartbeat) summary() (string, string) {
	status := "up"
	if h.Level == 2 {
		status = "down"
	}
	msg := []string{"OK", "WARN", "CRIT"}[h.Level]
	if len(h.Issues) > 0 {
		msg += " " + strings.Join(h.Issues, ",")
	}
	msg += fmt.Sprintf(" | CPU %s RAM %s free %s max %s wear %s SMART %d/%d",
		percent(h.CPU), percent(h.Memory), percent(h.Free), number(h.Temp, "C"), number(h.Wear, "%"), h.Smart, h.Disks)
	if h.workplace {
		msg += fmt.Sprintf(" | sync %s av %s upd %s", number(h.Sync, ""), number(h.AvAge, "d"), number(h.UpdateAge, "d"))
	}
	return status, msg
}

func (gw *gateway) push(ctx context.Context, token string, h heartbeat) bool {
	status, msg := h.summary()
	params := url.Values{"status": {status}, "msg": {msg}}
	req, e := http.NewRequestWithContext(ctx, http.MethodGet, gw.origin+"/api/push/"+token+"?"+params.Encode(), nil)
	if e != nil {
		return false
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("Cache-Control", "no-store")
	res, e := gw.client.Do(req)
	// HTTP error objects can contain a bearer URL. Never return or log them.
	if e != nil {
		note("Kuma request failed: unreachable, timed out or its certificate is not trusted")
		return false
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		// Kuma answers 404 for a paused monitor and for an unknown token alike.
		note("Kuma replied HTTP " + strconv.Itoa(res.StatusCode))
		return false
	}
	data, e := io.ReadAll(io.LimitReader(res.Body, 1025))
	var reply struct {
		OK bool `json:"ok"`
	}
	if e != nil || len(data) > 1024 || json.Unmarshal(data, &reply) != nil || !reply.OK {
		note("Kuma reply is not ok=true")
		return false
	}
	return true
}

func peerID(state *tls.ConnectionState) string {
	if state == nil || len(state.VerifiedChains) == 0 || len(state.VerifiedChains[0]) == 0 {
		return ""
	}
	leaf := state.VerifiedChains[0][0]
	if leaf.IsCA || leaf.KeyUsage&x509.KeyUsageDigitalSignature == 0 || len(leaf.Subject.Names) != 1 {
		return ""
	}
	for _, usage := range leaf.ExtKeyUsage {
		if usage == x509.ExtKeyUsageClientAuth {
			id := strings.ToLower(leaf.Subject.CommonName)
			if validID(id) {
				return id
			}
		}
	}
	return ""
}
func (gw *gateway) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Content-Type", "application/json")
	deny := func(code int) { w.WriteHeader(code); io.WriteString(w, "{\"ok\":false}") }
	if r.Method != "POST" || r.URL.RequestURI() != "/v1/heartbeat" {
		deny(404)
		return
	}
	target := gw.routes[peerID(r.TLS)]
	if target == nil {
		note("rejected: trusted certificate without an enrolled device ID or client usage")
		deny(403)
		return
	}
	mt, _, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
	if err != nil || mt != "application/json" || r.Header.Get("Content-Encoding") != "" {
		deny(415)
		return
	}
	data, err := io.ReadAll(http.MaxBytesReader(w, r.Body, maxBody))
	if err != nil {
		deny(413)
		return
	}
	now := time.Now()
	h, err := parse(data, now)
	if err != nil {
		note("rejected: malformed heartbeat or device clock off by more than 2 minutes")
		deny(400)
		return
	}
	gw.limit(&h)
	target.mu.Lock()
	if target.busy || now.Sub(target.lastTry) < 5*time.Second {
		target.mu.Unlock()
		note("rejected: heartbeats of one device less than 5 seconds apart")
		deny(429)
		return
	}
	if h.SentAt <= target.lastAccepted {
		target.mu.Unlock()
		note("rejected: heartbeat is not newer than the last accepted one")
		deny(409)
		return
	}
	target.busy = true
	target.lastTry = now
	target.mu.Unlock()
	ok := gw.push(r.Context(), target.token, h)
	target.mu.Lock()
	if ok {
		target.lastAccepted = h.SentAt
	}
	target.busy = false
	target.mu.Unlock()
	if !ok {
		deny(502)
		return
	}
	io.WriteString(w, "{\"ok\":true}")
}

// keypair re-reads the server certificate when its file changes: an ACME renewal must not need a restart.
type keypair struct {
	cert, key string
	mu        sync.Mutex
	stamp     time.Time
	pair      *tls.Certificate
}

func loadKeypair(cert, key string) (*keypair, error) {
	k := &keypair{cert: cert, key: key}
	if k.get(nil); k.pair == nil {
		return nil, invalid
	}
	return k, nil
}

func (k *keypair) get(*tls.ClientHelloInfo) (*tls.Certificate, error) {
	k.mu.Lock()
	defer k.mu.Unlock()
	if info, err := os.Stat(k.cert); err == nil && !info.ModTime().Equal(k.stamp) {
		// A renewal caught halfway fails here and is retried on the next handshake.
		if pair, err := tls.LoadX509KeyPair(k.cert, k.key); err == nil {
			k.pair, k.stamp = &pair, info.ModTime()
		} else if k.pair != nil {
			note("TLS: new gateway certificate cannot be loaded, serving the previous one")
		}
	}
	return k.pair, nil
}

// deviceCAs refuses the whole file if one CA is unreadable. CertPool.AppendCertsFromPEM skips it silently.
func deviceCAs(data []byte) (*x509.CertPool, error) {
	pool, count := x509.NewCertPool(), 0
	for {
		var block *pem.Block
		if block, data = pem.Decode(data); block == nil {
			break
		}
		cert, err := x509.ParseCertificate(block.Bytes)
		if err != nil {
			return nil, invalid
		}
		pool.AddCert(cert)
		count++
	}
	if count == 0 {
		return nil, invalid
	}
	return pool, nil
}

func server(path string) (*http.Server, error) {
	data, err := os.ReadFile(path)
	if err != nil || len(data) > 8<<20 {
		return nil, invalid
	}
	var c config
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.DisallowUnknownFields()
	if dec.Decode(&c) != nil || dec.Decode(&struct{}{}) != io.EOF {
		return nil, invalid
	}
	if _, _, err := net.SplitHostPort(c.Listen); err != nil {
		return nil, invalid
	}
	gw, err := newGateway(c)
	if err != nil {
		return nil, invalid
	}
	pair, err := loadKeypair(c.Cert, c.Key)
	if err != nil {
		return nil, invalid
	}
	data, err = os.ReadFile(c.CA)
	if err != nil {
		return nil, invalid
	}
	ca, err := deviceCAs(data)
	if err != nil {
		return nil, invalid
	}
	return &http.Server{Addr: c.Listen, Handler: gw, ReadHeaderTimeout: 4 * time.Second, ReadTimeout: 8 * time.Second, WriteTimeout: 12 * time.Second, IdleTimeout: 30 * time.Second,
		MaxHeaderBytes: 8192, ErrorLog: log.New(handshakes{}, "", 0),
		TLSConfig: &tls.Config{GetCertificate: pair.get, ClientCAs: ca, ClientAuth: tls.RequireAndVerifyClientCert, MinVersion: tls.VersionTLS12, SessionTicketsDisabled: true}}, nil
}

func main() {
	path := flag.String("config", "gateway.json", "path to gateway configuration")
	check := flag.Bool("check", false, "validate configuration, certificates and secrets, then exit")
	flag.Parse()
	srv, err := server(*path)
	if err != nil {
		log.Fatal("invalid configuration, routing, certificates or secret files")
	}
	if *check {
		fmt.Println("gateway configuration valid")
		return
	}
	ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer cancel()
	go func() {
		<-ctx.Done()
		shutdown, stop := context.WithTimeout(context.Background(), 12*time.Second)
		defer stop()
		srv.Shutdown(shutdown)
	}()
	log.Print("Puls gateway starting with required device certificates")
	if err := srv.ListenAndServeTLS("", ""); err != nil && !errors.Is(err, http.ErrServerClosed) {
		log.Fatal("gateway listener failed")
	}
}
