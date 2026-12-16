package main

import (
	"bytes"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/json"
	"encoding/pem"
	"io"
	"log"
	"math/big"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// Handshake reasons are logged by server goroutines after the client has already seen the failure.
type lockedLog struct {
	mu   sync.Mutex
	text bytes.Buffer
}

func (l *lockedLog) Write(p []byte) (int, error) {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.text.Write(p)
}
func (l *lockedLog) String() string {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.text.String()
}

// Each run builds a private, ephemeral trust chain. No OS trust store changes.
func issueMTLSCert(t *testing.T, serial int64, cn string, usage x509.ExtKeyUsage, ca *tls.Certificate) tls.Certificate {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal("cannot create test key")
	}
	leaf := &x509.Certificate{
		SerialNumber: big.NewInt(serial), Subject: pkix.Name{CommonName: cn},
		NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour),
		BasicConstraintsValid: true, KeyUsage: x509.KeyUsageDigitalSignature,
	}
	parent, signer := leaf, key
	if ca == nil {
		leaf.IsCA = true
		leaf.KeyUsage |= x509.KeyUsageCertSign
	} else {
		parent, signer = ca.Leaf, ca.PrivateKey.(*ecdsa.PrivateKey)
		leaf.ExtKeyUsage = []x509.ExtKeyUsage{usage}
		if usage == x509.ExtKeyUsageServerAuth {
			leaf.IPAddresses = []net.IP{net.IPv4(127, 0, 0, 1)}
		}
	}
	der, err := x509.CreateCertificate(rand.Reader, leaf, parent, &key.PublicKey, signer)
	if err != nil {
		t.Fatal("cannot sign test certificate")
	}
	parsed, err := x509.ParseCertificate(der)
	if err != nil {
		t.Fatal("cannot parse test certificate")
	}
	return tls.Certificate{Certificate: [][]byte{der}, PrivateKey: key, Leaf: parsed}
}

func TestGatewayMutualTLS(t *testing.T) {
	const idA = "00000000-0000-4000-8000-000000000001"
	const idB = "00000000-0000-4000-8000-000000000002"
	const otherID = "00000000-0000-4000-8000-000000000003"
	tokenA, tokenB := rand.Text(), rand.Text()
	t.Setenv("PULS_MTLS_TEST_A_TOKEN", tokenA)
	t.Setenv("PULS_MTLS_TEST_B_TOKEN", tokenB)
	var logs lockedLog
	original := log.Writer()
	log.SetOutput(&logs)
	defer log.SetOutput(original)

	type delivery struct {
		device, status, message string
		safe                    bool
	}
	calls := make(chan delivery, 32)
	var mode atomic.Int32
	kuma := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		q := r.URL.Query()
		d := delivery{status: q.Get("status"), message: q.Get("msg")}
		switch r.URL.Path {
		case "/api/push/" + tokenA:
			d.device = "A"
		case "/api/push/" + tokenB:
			d.device = "B"
		}
		d.safe = r.TLS != nil && r.Method == http.MethodGet && r.Header.Get("Cache-Control") == "no-store" &&
			r.Header.Get("Authorization") == "" && len(q) == 2 && len(q["status"]) == 1 && len(q["msg"]) == 1
		calls <- d
		w.Header().Set("Content-Type", "application/json")
		switch mode.Load() {
		case 1:
			w.WriteHeader(http.StatusNotFound)
			io.WriteString(w, tokenA)
		case 2:
			io.WriteString(w, "{\"ok\":false}")
		case 3:
			io.WriteString(w, "not JSON")
		case 4:
			w.Header().Set("Location", "/should-not-be-requested")
			w.WriteHeader(http.StatusFound)
		case 5:
			io.WriteString(w, strings.Repeat(" ", 1025)+"{\"ok\":true}")
		default:
			io.WriteString(w, "{\"ok\":true}")
		}
	}))
	defer kuma.Close()

	ca := issueMTLSCert(t, 1, "test root", 0, nil)
	site := issueMTLSCert(t, 2, "loopback", x509.ExtKeyUsageServerAuth, &ca)
	deviceA := issueMTLSCert(t, 3, idA, x509.ExtKeyUsageClientAuth, &ca)
	deviceB := issueMTLSCert(t, 4, idB, x509.ExtKeyUsageClientAuth, &ca)
	unknown := issueMTLSCert(t, 5, otherID, x509.ExtKeyUsageClientAuth, &ca)
	badUsage := issueMTLSCert(t, 6, idA, x509.ExtKeyUsageServerAuth, &ca)
	foreignCA := issueMTLSCert(t, 7, "other root", 0, nil)
	impostor := issueMTLSCert(t, 8, idA, x509.ExtKeyUsageClientAuth, &foreignCA)
	root := t.TempDir()
	save := func(name string, data []byte) string {
		path := filepath.Join(root, name)
		if err := os.WriteFile(path, data, 0600); err != nil {
			t.Fatal("cannot write test fixture")
		}
		return path
	}
	private, err := x509.MarshalPKCS8PrivateKey(site.PrivateKey)
	if err != nil {
		t.Fatal("cannot encode ephemeral key")
	}
	cfg := config{
		Listen: "127.0.0.1:0", Kuma: kuma.URL, WearLimit: 60,
		Cert:    save("server.crt", pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: site.Leaf.Raw})),
		Key:     save("server.key", pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: private})),
		CA:      save("root.crt", pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: ca.Leaf.Raw})),
		Devices: []enrollment{{ID: idA, TokenEnv: "PULS_MTLS_TEST_A_TOKEN"}, {ID: idB, TokenEnv: "PULS_MTLS_TEST_B_TOKEN"}},
	}
	data, err := json.Marshal(cfg)
	if err != nil {
		t.Fatal("cannot encode test config")
	}
	srv, err := server(save("gateway.json", data))
	if err != nil {
		t.Fatal("production server rejected test config")
	}
	gw := srv.Handler.(*gateway)
	// Keep the production TLS validation and redirect policy; trust only this mock.
	pool := x509.NewCertPool()
	pool.AddCert(kuma.Certificate())
	gw.client.Transport.(*http.Transport).TLSClientConfig.RootCAs = pool
	defer gw.client.CloseIdleConnections()
	listener, err := net.Listen("tcp4", srv.Addr)
	if err != nil {
		t.Fatal("cannot bind loopback")
	}
	done := make(chan error, 1)
	go func() { done <- srv.ServeTLS(listener, "", "") }()
	defer func() {
		srv.Close()
		if <-done != http.ErrServerClosed {
			t.Error("unexpected gateway exit")
		}
	}()

	roots := x509.NewCertPool()
	roots.AddCert(ca.Leaf)
	wear := 5
	post := func(cert *tls.Certificate, level int, issue string, stamp int64, want int) {
		t.Helper()
		options := &tls.Config{RootCAs: roots, MinVersion: tls.VersionTLS12}
		if cert != nil {
			// Force presentation even when the advertised CA does not match.
			options.GetClientCertificate = func(*tls.CertificateRequestInfo) (*tls.Certificate, error) { return cert, nil }
		}
		client := &http.Client{Timeout: 5 * time.Second, Transport: &http.Transport{TLSClientConfig: options, DisableKeepAlives: true}}
		defer client.CloseIdleConnections()
		cpu, memory, free, temp := 25.0, 50.0, 20.0, 42
		h := heartbeat{Schema: 1, SentAt: stamp, Level: level, CPU: &cpu, Memory: &memory, Free: &free, Temp: &temp, Wear: &wear,
			Disks: 1, Smart: 1, Issues: []string{}, Agent: "1.2.3"}
		if issue != "" {
			h.Issues = append(h.Issues, issue)
		}
		body, err := json.Marshal(h)
		if err != nil {
			t.Fatal("cannot encode heartbeat")
		}
		res, err := client.Post("https://"+listener.Addr().String()+"/v1/heartbeat", "application/json", bytes.NewReader(body))
		if want == 0 {
			if err == nil {
				res.Body.Close()
				t.Fatal("invalid TLS peer reached HTTP")
			}
			return
		}
		if err != nil {
			t.Fatalf("unexpected heartbeat transport failure (%T)", err)
		}
		defer res.Body.Close()
		reply, err := io.ReadAll(io.LimitReader(res.Body, 256))
		expected := "{\"ok\":false}"
		if want == 200 {
			expected = "{\"ok\":true}"
		}
		if err != nil || res.StatusCode != want || string(reply) != expected || res.Header.Get("Cache-Control") != "no-store" || res.Header.Get("Location") != "" {
			t.Fatalf("unexpected gateway response; status %d, want %d", res.StatusCode, want)
		}
	}
	delivered := func(device, status, prefix string) {
		t.Helper()
		if len(calls) != 1 {
			t.Fatal("expected exactly one upstream call")
		}
		d := <-calls
		if !d.safe || d.device != device || d.status != status || d.message != prefix+" | CPU 25.0% RAM 50.0% free 20.0% max 42C wear "+strconv.Itoa(wear)+"% SMART 1/1" {
			t.Fatal("upstream route, state or sanitized summary mismatch")
		}
	}
	// Advance only the test route's retry window, keeping replay protection intact.
	expireWindow := func() {
		r := gw.routes[idA]
		r.mu.Lock()
		r.lastTry = time.Now().Add(-time.Minute)
		r.mu.Unlock()
	}
	stamp := time.Now().Unix() - 10
	post(nil, 0, "", stamp, 0)
	post(&badUsage, 0, "", stamp, 0)
	post(&impostor, 0, "", stamp, 0)
	post(&unknown, 0, "", stamp, 403)
	if len(calls) != 0 {
		t.Fatal("untrusted device reached upstream")
	}
	post(&deviceA, 0, "", stamp, 200)
	delivered("A", "up", "OK")
	post(&deviceB, 1, "temperature", stamp, 200)
	delivered("B", "up", "WARN temperature")
	expireWindow()
	post(&deviceA, 0, "", stamp, 409)
	if len(calls) != 0 {
		t.Fatal("replayed heartbeat was forwarded")
	}
	post(&deviceA, 2, "media", stamp+1, 200)
	delivered("A", "down", "CRIT media")
	for _, scenario := range []int32{1, 2, 3, 4, 5, 0} {
		expireWindow()
		mode.Store(scenario)
		want := 502
		if scenario == 0 {
			want = 200
		}
		post(&deviceA, 0, "", stamp+2, want)
		delivered("A", "up", "OK")
	}
	wear = 61
	expireWindow()
	post(&deviceA, 0, "", stamp+3, 200)
	delivered("A", "down", "CRIT wear")
	// An operator tells a certificate, enrollment, replay and Kuma failure apart from the log alone.
	for _, reason := range []string{
		"TLS: client sent no certificate", "TLS: client certificate is not issued by the device CA or lacks client usage",
		"rejected: trusted certificate without an enrolled device ID", "rejected: heartbeat is not newer than the last accepted one",
		"Kuma replied HTTP 404", "Kuma replied HTTP 302", "Kuma reply is not ok=true",
	} {
		for wait := 0; !strings.Contains(logs.String(), reason); wait++ {
			if wait == 200 {
				t.Fatalf("log does not explain: %s", reason)
			}
			time.Sleep(10 * time.Millisecond)
		}
	}
	text := logs.String()
	if strings.Count(text, "TLS: client certificate is not issued") != 1 {
		t.Fatal("a repeated reason must be logged once a minute at most")
	}
	for _, private := range []string{tokenA, tokenB, "/api/push/", idA, idB, otherID, "127.0.0.1"} {
		if strings.Contains(text, private) {
			t.Fatal("credentials, device identities or peer addresses appeared in gateway logs")
		}
	}
}

func TestHandshakeReasons(t *testing.T) {
	var logs lockedLog
	original := log.Writer()
	log.SetOutput(&logs)
	defer log.SetOutput(original)
	for line, reason := range map[string]string{
		"http: TLS handshake error from 192.0.2.1:5: tls: client didn't provide a certificate":                                             "TLS: client sent no certificate",
		"http: TLS handshake error from 192.0.2.1:5: tls: failed to verify certificate: x509: certificate has expired or is not yet valid": "TLS: client certificate expired or not yet valid",
		"http: TLS handshake error from 192.0.2.1:5: tls: failed to verify certificate: x509: certificate signed by unknown authority":     "TLS: client certificate is not issued by the device CA or lacks client usage",
		"http: TLS handshake error from 192.0.2.1:5: tls: failed to parse client certificate: x509: negative serial number":                "TLS: client certificate or its issuer cannot be parsed",
		// The client's alert about OUR certificate. It must not read as a problem with the client's one.
		"http: TLS handshake error from 192.0.2.1:5: remote error: tls: expired certificate":           "TLS: client refused the gateway certificate",
		"http: TLS handshake error from 192.0.2.1:5: remote error: tls: unknown certificate authority": "TLS: client refused the gateway certificate",
	} {
		noteMu.Lock()
		noteLast = map[string]time.Time{}
		noteMu.Unlock()
		before := logs.String()
		handshakes{}.Write([]byte(line))
		if got := strings.TrimSpace(strings.TrimPrefix(logs.String(), before)); !strings.HasSuffix(got, reason) || strings.Contains(got, "192.0.2.1") {
			t.Errorf("%q logged as %q, want %q", line, got, reason)
		}
	}
}

// An ACME client replaces the files every two months. The gateway must pick the new pair up without a restart.
func TestCertificateReload(t *testing.T) {
	var logs lockedLog
	original := log.Writer()
	log.SetOutput(&logs)
	defer log.SetOutput(original)
	ca := issueMTLSCert(t, 1, "test root", 0, nil)
	dir := t.TempDir()
	crt, key := filepath.Join(dir, "server.crt"), filepath.Join(dir, "server.key")
	stamp := time.Now().Add(-time.Hour)
	install := func(serial int64) {
		t.Helper()
		pair := issueMTLSCert(t, serial, "loopback", x509.ExtKeyUsageServerAuth, &ca)
		private, err := x509.MarshalPKCS8PrivateKey(pair.PrivateKey)
		if err != nil {
			t.Fatal("cannot encode ephemeral key")
		}
		// Key first, then the certificate, as an ACME client may be caught halfway.
		stamp = stamp.Add(time.Minute)
		for path, block := range map[string]*pem.Block{key: {Type: "PRIVATE KEY", Bytes: private}, crt: {Type: "CERTIFICATE", Bytes: pair.Leaf.Raw}} {
			if os.WriteFile(path, pem.EncodeToMemory(block), 0600) != nil || os.Chtimes(path, stamp, stamp) != nil {
				t.Fatal("cannot write test fixture")
			}
		}
	}
	served := func(k *keypair) int64 {
		t.Helper()
		pair, err := k.get(nil)
		if err != nil || pair == nil {
			t.Fatal("no certificate served")
		}
		leaf, err := x509.ParseCertificate(pair.Certificate[0])
		if err != nil {
			t.Fatal("cannot parse served certificate")
		}
		return leaf.SerialNumber.Int64()
	}
	install(10)
	k, err := loadKeypair(crt, key)
	if err != nil || served(k) != 10 {
		t.Fatal("initial certificate not served")
	}
	install(11)
	if served(k) != 11 {
		t.Fatal("renewed certificate not picked up")
	}
	stamp = stamp.Add(time.Minute)
	if os.WriteFile(crt, []byte("half-written"), 0600) != nil || os.Chtimes(crt, stamp, stamp) != nil {
		t.Fatal("cannot write test fixture")
	}
	if served(k) != 11 || !strings.Contains(logs.String(), "TLS: new gateway certificate cannot be loaded") {
		t.Fatal("a broken renewal must keep the previous certificate and say so")
	}
	install(12)
	if served(k) != 12 {
		t.Fatal("gateway did not recover after a broken renewal")
	}
	if _, err := loadKeypair(crt, filepath.Join(dir, "missing.key")); err == nil {
		t.Fatal("startup must fail without a usable pair")
	}
}

// Public test certificate with serial -5. Go cannot issue one, Intune device CAs may carry one.
const negativeSerialCA = `-----BEGIN CERTIFICATE-----
MIIBljCCATygAwIBAgIB+zAKBggqhkjOPQQDAjAiMSAwHgYDVQQDDBdOZWdhdGl2
ZSBTZXJpYWwgVGVzdCBDQTAeFw0yNjEyMTUxMjQ4MzRaFw0zNjEyMTIxMjQ4MzRa
MCIxIDAeBgNVBAMMF05lZ2F0aXZlIFNlcmlhbCBUZXN0IENBMFkwEwYHKoZIzj0C
AQYIKoZIzj0DAQcDQgAEREP2kI6foPHpXUEAv2iSC94WqH6COpOkmTDG3EBjegTM
ZCSYJnBM2nrqcVyfgq4JSFD1xm0ZM/wfnUdiTTIVrKNjMGEwHQYDVR0OBBYEFAbJ
NBvqY1ILN8nysMyYYKLNqW0GMB8GA1UdIwQYMBaAFAbJNBvqY1ILN8nysMyYYKLN
qW0GMA8GA1UdEwEB/wQFMAMBAf8wDgYDVR0PAQH/BAQDAgIEMAoGCCqGSM49BAMC
A0gAMEUCIQDmd2e7kuT9igIoMtuGHP3OrXqChT81wMv+qBmO/aXIUgIgS086Q8q9
ARSFnKhwpdbdymcUiYetAdNhSWmwV3n3G1s=
-----END CERTIFICATE-----`

func TestDeviceCAs(t *testing.T) {
	ca := issueMTLSCert(t, 1, "Device CA", x509.ExtKeyUsageClientAuth, nil)
	good := string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: ca.Certificate[0]}))
	broken := string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: []byte("broken")}))
	if _, err := deviceCAs([]byte(negativeSerialCA + "\n" + good)); err != nil {
		t.Fatal("CA with a negative serial was refused")
	}
	for _, bad := range []string{"", good + broken, broken + good} {
		if _, err := deviceCAs([]byte(bad)); err == nil {
			t.Fatal("unreadable CA was skipped silently")
		}
	}
}
