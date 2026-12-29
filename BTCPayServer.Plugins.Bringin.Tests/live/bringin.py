"""A stand-in for Bringin's business API that takes real regtest payments. Nothing here is Bringin's code."""
import base64
import http.server
import json
import ssl
import sys
import threading
import time
import urllib.request

KEY = "brg_test_" + "A" * 43
BUSINESS = "11111111-2222-3333-4444-555555555555"
RATE = 100_000
state = {"revoked": False, "deposits": {}, "by_key": {}, "wallets": {}, "asked": []}
lock = threading.RLock()


def lnd(path, body=None, method=None):
    request = urllib.request.Request("http://127.0.0.1:35532" + path, method=method,
                                     data=None if body is None else json.dumps(body).encode())
    return json.load(urllib.request.urlopen(request, timeout=20))


def bitcoin(method, *params, wallet="outside"):
    request = urllib.request.Request("http://127.0.0.1:43782/" + (f"wallet/{wallet}" if wallet else ""),
                                     data=json.dumps({"id": 1, "method": method, "params": params}).encode())
    request.add_header("Authorization", "Basic " + base64.b64encode(b"ceiwHEbqWI83:DwubwWsoo3").decode())
    try:
        return json.load(urllib.request.urlopen(request, timeout=60))["result"]
    except urllib.error.HTTPError as e:
        raise RuntimeError(f"{method}: {e.read().decode()}") from e


def address_of(xpub, kind):
    descriptor = bitcoin("getdescriptorinfo", f"{kind}({xpub}/0/0)")["descriptor"]
    return bitcoin("deriveaddresses", descriptor)[0]


class Refused(Exception):
    def __init__(self, status, code, message, reason=None):
        self.status, self.answer = status, {"errorCode": code, "errorMessage": message, "errorDetails": {"reason": reason}}


def arrived(deposit):
    try:
        transaction = bitcoin("gettransaction", deposit["txid"]) if deposit["txid"] else None
    except RuntimeError:
        return False  # not seen yet
    return transaction is not None and transaction["confirmations"] > 0 and any(
        d["category"] == "receive" and d["address"] == deposit["address"] and round(d["amount"] * 1e8) == deposit["amountSats"]
        for d in transaction["details"])


def shown(deposit):
    if deposit["method"] == "lightning":
        paid = lnd("/v1/invoice/" + deposit["hash"])["state"] == "SETTLED"
    else:
        paid = arrived(deposit)
    return {k: v for k, v in deposit.items() if k != "hash"} | {
        "status": "converted" if paid else "waiting",
        "eurosCredited": f"{deposit['amountSats'] * RATE / 1e8:.2f}" if paid else None}


def order(method, body, key):
    with lock:
        if key in state["by_key"]:
            return state["by_key"][key]
        name = f"dep-{len(state['deposits']) + 1}"
        deposit = {"depositId": name, "method": method, "amountSats": body["amountSats"], "invoice": None,
                   "expiresAt": None, "address": None, "txid": None}
        if method == "lightning":
            invoice = lnd("/v1/invoices", {"value": str(body["amountSats"]), "expiry": "600", "memo": body["reference"]})
            deposit |= {"invoice": invoice["payment_request"], "hash": base64.b64decode(invoice["r_hash"]).hex(),
                        "expiresAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 600))}
        else:
            if not state["wallets"].get(body["walletId"], {}).get("verified"):
                raise Refused(409, "1378", "Verify the wallet first.")
            deposit["address"] = bitcoin("getnewaddress")
        state["deposits"][name] = state["by_key"][key] = deposit
        return deposit


def wallet_answer(wallet):
    return {"walletId": wallet["id"], "status": "verified" if wallet["verified"] else "needs_signature",
            "proof": None if wallet["verified"] else {"address": wallet["address"], "message": wallet["message"]}}


def answer(method, path, body, key):
    if path == "me":
        return {"businessId": BUSINESS, "business": "Test Bakery OÜ", "keyName": "Web shop",
                "scopes": ["deposits:create", "deposits:read"], "expiresAt": "2027-12-01T00:00:00Z",
                "ownWalletsConfirmed": True, "yourIp": "127.0.0.1"}
    if path == "deposit-options":
        return {"autoSwapActive": True, "eurosPerBitcoin": RATE,
                "lightning": {"minimumSats": 1000, "maximumSats": 950_000, "minimumEuros": 1, "maximumEuros": 950},
                "onchain": {"minimumSats": 950_000, "maximumSats": None, "minimumEuros": 950, "maximumEuros": None}}
    parts = path.split("/")
    if method == "POST" and path in ("deposits/lightning", "deposits/onchain"):
        return shown(order(parts[1], body, key))
    if parts[0] == "deposits":
        deposit = state["deposits"].get(parts[1])
        if deposit is None:
            raise Refused(404, "1376", "Unknown deposit.")
        if parts[2:] == ["transaction"]:
            deposit["txid"] = body["txid"]
        return shown(deposit)
    if path == "wallets":
        kind = {"BIP84": "wpkh", "BIP44": "pkh"}[body["scriptType"]]
        address = address_of(body["xpub"], kind)
        wallet = state["wallets"].setdefault("w1", {"id": "w1", "verified": False, "xpub": body["xpub"], "address": address})
        wallet["message"] = f"I am verifying ownership of the wallet address {address} as {BUSINESS}. This message was signed on " \
                            f"{time.strftime('%d/%m/%Y', time.gmtime())} to confirm my control over this wallet."
        return wallet_answer(wallet)
    if parts[0] == "wallets":
        wallet = state["wallets"][parts[1]]
        if parts[2:] == ["verify"]:
            # Bitcoin Core only knows the legacy form: same key, header 8 lower.
            raw = bytearray(base64.b64decode(body["signature"]))
            if not (len(raw) == 65 and 39 <= raw[0] <= 42):
                raise Refused(400, "1379", f"Not a signature of a SegWit address: {len(raw)} bytes, {raw[0]}")
            raw[0] -= 8
            wallet["verified"] = bitcoin("verifymessage", address_of(wallet["xpub"], "pkh"), base64.b64encode(raw).decode(), wallet["message"])
            if not wallet["verified"]:
                raise Refused(400, "1379", "The signature does not match the wallet.")
        return wallet_answer(wallet)
    raise Refused(404, "404", "Not found")


class Handler(http.server.BaseHTTPRequestHandler):
    def handle_any(self):
        path = self.path.removeprefix("/api/v0/business-api/")
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or b"null") \
            if "chunked" not in (self.headers.get("Transfer-Encoding") or "") else json.loads(self.chunks())
        state["asked"].append(f"{self.command} {path}")
        try:
            if self.headers.get("Authorization") != "Bearer " + KEY or state["revoked"]:
                raise Refused(401, "1382", "This API key was revoked. Create a new one in Bringin.")
            status, result = 200, answer(self.command, path, body, self.headers.get("Idempotency-Key"))
        except Refused as e:
            status, result = e.status, e.answer
        except Exception as e:
            print("stand-in:", repr(e), flush=True)
            status, result = 500, {"errorCode": "500", "errorMessage": "Fault"}
        content = json.dumps(result).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(content)))
        self.end_headers()
        self.wfile.write(content)

    def chunks(self):
        data = b""
        while size := int(self.rfile.readline(), 16):
            data += self.rfile.read(size)
            self.rfile.readline()
        self.rfile.readline()
        return data or b"null"

    do_GET = do_POST = handle_any

    def log_message(self, *_):
        pass


def serve(certificate, key, port=443):
    server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certificate, key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    threading.Thread(target=server.serve_forever, daemon=True).start()


if __name__ == "__main__":
    serve(sys.argv[1], sys.argv[2])
    threading.Event().wait()
