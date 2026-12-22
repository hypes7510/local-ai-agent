import argparse
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from ipaddress import IPv4Address
from pathlib import Path
import re
import secrets
import socket
import time

PACKAGE = "Local AI Compute Host v25.zip"
TRANSFER_SECONDS = 3600


def private_lan(address):
    parts = IPv4Address(address).packed
    return parts[0] == 10 or parts[:2] == b"\xc0\xa8" or parts[0] == 172 and 16 <= parts[1] <= 31


def main():
    parser = argparse.ArgumentParser(description="Offer the Compute Host installer over the home LAN for one hour.")
    parser.add_argument("address", help="This PC's private IPv4 address")
    parser.add_argument("--port", type=int, default=11437)
    parser.add_argument("--receiver", help="Optional recipient PC's private IPv4 address")
    args = parser.parse_args()
    if not private_lan(args.address) or args.receiver and not private_lan(args.receiver):
        parser.error("A private LAN IPv4 address is required.")
    package = Path(__file__).resolve().with_name(PACKAGE)
    if not package.is_file():
        parser.error("Keep this launcher next to the Compute Host ZIP.")
    token = secrets.token_urlsafe(24)
    route = f"/{token}/installer.zip"
    deadline = time.monotonic() + TRANSFER_SECONDS

    class DownloadHandler(BaseHTTPRequestHandler):
        def setup(self):
            self.request.settimeout(12)
            super().setup()

        def log_message(self, *_):
            pass

        def do_HEAD(self):
            self.download(False)

        def do_GET(self):
            self.download(True)

        def download(self, body):
            if time.monotonic() >= deadline or not private_lan(self.client_address[0]):
                self.send_error(HTTPStatus.NOT_FOUND)
                return
            if args.receiver and self.client_address[0] != args.receiver:
                self.send_error(HTTPStatus.NOT_FOUND)
                return
            if not secrets.compare_digest(self.path, route):
                self.send_error(HTTPStatus.NOT_FOUND)
                return
            with package.open("rb") as source:
                size = package.stat().st_size
                first, last = 0, size - 1
                range_header = self.headers.get("Range")
                if range_header:
                    match = re.fullmatch(r"bytes=([0-9]{1,15})-([0-9]{0,15})", range_header)
                    if not match:
                        self.send_error(HTTPStatus.REQUESTED_RANGE_NOT_SATISFIABLE)
                        return
                    first = int(match[1])
                    last = min(int(match[2]), last) if match[2] else last
                    if first > last:
                        self.send_error(HTTPStatus.REQUESTED_RANGE_NOT_SATISFIABLE)
                        return
                self.send_response(HTTPStatus.PARTIAL_CONTENT if range_header else HTTPStatus.OK)
                self.send_header("Content-Type", "application/zip")
                self.send_header("Content-Disposition", f'attachment; filename="{PACKAGE}"')
                self.send_header("Cache-Control", "no-store")
                self.send_header("X-Content-Type-Options", "nosniff")
                self.send_header("Accept-Ranges", "bytes")
                self.send_header("Content-Length", str(last - first + 1))
                if range_header:
                    self.send_header("Content-Range", f"bytes {first}-{last}/{size}")
                self.end_headers()
                if not body:
                    return
                source.seek(first)
                remaining = last - first + 1
                try:
                    while remaining and time.monotonic() < deadline:
                        chunk = source.read(min(remaining, 1024 * 1024))
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                        remaining -= len(chunk)
                except (ConnectionError, TimeoutError, socket.timeout):
                    pass

    with ThreadingHTTPServer((args.address, args.port), DownloadHandler) as server:
        server.timeout = 1
        print("Open this private download on the second PC:", flush=True)
        print(f"http://{args.address}:{server.server_port}{route}", flush=True)
        print("Only this installer is offered. The link expires in one hour. Ctrl+C closes it.", flush=True)
        try:
            while time.monotonic() < deadline:
                server.handle_request()
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
