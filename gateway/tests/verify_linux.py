#!/usr/bin/env python3
"""Linux/WSL smoke test: python3 tests/verify_linux.py ./puls-gateway

Requires Python 3.8+ and OpenSSL 1.1.1+. Both TLS servers use loopback.
Only generated fixtures are used. No existing gateway config is read.
"""
import argparse
import http.client
import http.server
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import ssl
import subprocess
import tempfile
import threading
import time
from urllib.parse import parse_qs, urlsplit


HOST = "127.0.0.1"
DEVICE = "00000000-0000-4000-8000-000000000001"


def certificates(env):
    def run(*args):
        subprocess.run(["openssl", *args], env=env, check=True, timeout=15,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    key = ["-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes"]
    run("req", "-x509", *key, "-days", "1", "-keyout", "ca.key", "-out", "ca.crt",
        "-subj", "/CN=Temporary test CA", "-addext", "basicConstraints=critical,CA:TRUE")
    for role, subject, usage in (("server", "localhost", "serverAuth\nsubjectAltName=IP:" + HOST),
                                 ("device", DEVICE, "clientAuth")):
        run("req", "-new", *key, "-keyout", role + ".key", "-out", role + ".csr",
            "-subj", "/CN=" + subject)
        Path("ext.cnf").write_text("basicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                                   "extendedKeyUsage=" + usage + "\n")
        run("x509", "-req", "-in", role + ".csr", "-CA", "ca.crt", "-CAkey", "ca.key",
            "-CAcreateserial", "-out", role + ".crt", "-days", "1", "-extfile", "ext.cnf")


def heartbeat(proc, port):
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    ctx.load_verify_locations("ca.crt")
    ctx.minimum_version = ctx.maximum_version = ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain("device.crt", "device.key")
    client = http.client.HTTPSConnection(HOST, port, context=ctx, timeout=7)
    try:
        deadline = time.monotonic() + 5
        while True:
            if proc.poll() is not None or time.monotonic() >= deadline:
                raise RuntimeError("gateway did not start")
            try:
                client.connect()
                break
            except ConnectionRefusedError:
                time.sleep(0.05)
        body = dict(schema=1, sentAt=int(time.time()), level=1, cpuPct=25, memoryPct=50,
                    minFreePct=20, maxDiskC=78, maxWearPct=5, diskCount=1, smartCount=1,
                    issues=["temperature"], agentVersion="1.0.0")
        client.request("POST", "/v1/heartbeat", json.dumps(body), {"Content-Type": "application/json"})
        reply = client.getresponse()
        if reply.status != 200 or reply.read(1025) != b'{"ok":true}':
            raise RuntimeError("missing gateway acknowledgement")
    finally:
        client.close()


def verify(binary):
    shutil.copyfile(binary, "puls-gateway")
    Path("puls-gateway").chmod(0o700)
    env = {"PATH": os.defpath, "HOME": str(Path.cwd())}
    certificates(env)
    token = secrets.token_hex(16)
    Path("token").write_text(token + "\n")
    deliveries = []

    class Receiver(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            url = urlsplit(self.path)
            query = parse_qs(url.query, keep_blank_values=True)
            deliveries.append(url.path == "/api/push/" + token and set(query) == {"status", "msg"}
                              and query["status"] == ["up"] and len(query["msg"]) == 1
                              and query["msg"][0].startswith("WARN temperature | "))
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b'{"ok":true}')

    with http.server.HTTPServer((HOST, 0), Receiver) as kuma:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain("server.crt", "server.key")
        kuma.socket = ctx.wrap_socket(kuma.socket, server_side=True)
        with socket.socket() as sock:
            sock.bind((HOST, 0))
            port = sock.getsockname()[1]
        config = dict(listen=f"{HOST}:{port}", kumaOrigin=f"https://{HOST}:{kuma.server_port}",
                      certificateFile="server.crt", privateKeyFile="server.key", clientCaFile="ca.crt",
                      devices=[dict(id=DEVICE, tokenFile="token")])
        Path("gateway.json").write_text(json.dumps(config))
        Path("empty").mkdir()
        env.update(SSL_CERT_FILE=str(Path("ca.crt").resolve()), SSL_CERT_DIR=str(Path("empty").resolve()))
        command = ["./puls-gateway", "-config", "gateway.json"]
        subprocess.run(command + ["-check"], env=env, check=True, timeout=10,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        thread = threading.Thread(target=kuma.serve_forever, daemon=True)
        thread.start()
        try:
            with subprocess.Popen(command, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
                try:
                    heartbeat(proc, port)
                finally:
                    proc.terminate()
                    try:
                        logs, _ = proc.communicate(timeout=6)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.communicate()
                        raise RuntimeError("gateway shutdown timed out") from None
                if token.encode() in logs or deliveries != [True]:
                    raise RuntimeError("unexpected downstream request or unsafe logging")
        finally:
            kuma.shutdown()
            thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    binary = parser.parse_args().binary.resolve(strict=True)
    original = Path.cwd()
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="puls-gateway-test-", dir="/tmp") as work:
        try:
            os.chdir(work)
            verify(binary)
        finally:
            os.chdir(original)
    print("PASS Linux gateway, TLS 1.2 client certificate, synthetic WARN, one verified HTTPS Push")
