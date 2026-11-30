# SPDX-License-Identifier: GPL-3.0-or-later

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import shutil
import ssl
import subprocess
import tempfile
from threading import Thread
import unittest
from unittest.mock import patch

from jellyfin import Catalog
from library_operations import OperationError


@unittest.skipUnless(shutil.which("openssl"), "OpenSSL is required for the HTTPS fixture")
class TransportTests(unittest.TestCase):
    def test_trusted_https_and_no_credential_forwarding_on_redirect(self):
        calls = []
        actor, shelf = "a" * 32, "b" * 32
        key = secrets.token_hex(32)

        class Fixture(BaseHTTPRequestHandler):
            def do_GET(self):
                calls.append((self.path, self.headers.get("Authorization")))
                if self.path == f"/jellyfin/Users/{actor}":
                    body = json.dumps({"Id": actor, "Policy": {"IsDisabled": False}}).encode()
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    self.wfile.write(body)
                else:
                    self.send_response(302)
                    self.send_header("Location", "/credential-sink")
                    self.end_headers()

            def log_message(self, format, *args):
                pass

        with tempfile.TemporaryDirectory() as directory:
            cert, private = (Path(directory) / name for name in ("cert.pem", "key.pem"))
            subprocess.run(
                ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                 "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                 "-out", str(cert), "-keyout", str(private)],
                check=True, capture_output=True, timeout=15,
            )
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.load_cert_chain(cert, private)
            with ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
                server.socket = context.wrap_socket(server.socket, server_side=True)
                thread = Thread(target=server.serve_forever, daemon=True)
                thread.start()
                try:
                    url = f"https://127.0.0.1:{server.server_port}/jellyfin"
                    with self.assertRaises(OperationError) as rejected:
                        Catalog(url, shelf, "/books", key).policy(actor)
                    self.assertEqual(rejected.exception.status, 503)
                    self.assertEqual(calls, [])
                    with patch.dict(os.environ, {"SSL_CERT_FILE": str(cert)}):
                        catalog = Catalog(url, shelf, "/books", key)
                        self.assertIs(catalog.policy(actor)["IsDisabled"], False)
                        with self.assertRaises(OperationError) as rejected:
                            catalog.get("/redirect")
                        self.assertEqual(rejected.exception.status, 503)
                    self.assertEqual([path for path, _ in calls], [f"/jellyfin/Users/{actor}", "/jellyfin/redirect"])
                    self.assertTrue(all(f'Token="{key}"' in header for _, header in calls))
                finally:
                    server.shutdown()
                    thread.join()
