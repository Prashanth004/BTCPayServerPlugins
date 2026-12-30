"""
The packaged plugin on a real BTCPay Server with real regtest coins: installed, connected and used through the
pages, paid over Lightning and onchain. Only Bringin is a stand-in, see bringin.py. Runs in the workflow.
"""
import base64
import json
import os
import subprocess
import sys
import time
import urllib.request

from playwright.sync_api import sync_playwright

import bringin
from bringin import bitcoin

SERVER = "http://127.0.0.1:14142"
WHO = ("admin@example.com", "correct-horse-battery")
plugin, server_dll, work = sys.argv[1:4]
failed = []
on_failure = lambda: None


def check(ok, what):
    print(("ok    " if ok else "FAIL  ") + what, flush=True)
    if not ok:
        failed.append(what)


def until(what, test, seconds=180):
    end = time.time() + seconds
    last = None
    while time.time() < end:
        try:
            if result := test():
                return result
        except Exception as e:
            last = e
        time.sleep(2)
    raise TimeoutError(f"{what} (last: {last!r})")


def api(method, path, body=None):
    request = urllib.request.Request(SERVER + "/api/v1/" + path, method=method,
                                     data=None if body is None else json.dumps(body).encode())
    request.add_header("Content-Type", "application/json")
    request.add_header("Authorization", "Basic " + base64.b64encode(":".join(WHO).encode()).decode())
    try:
        return json.loads(urllib.request.urlopen(request, timeout=60).read() or b"null")
    except urllib.error.HTTPError as e:
        raise RuntimeError(f"{method} {path}: {e.code} {e.read().decode()[:500]}") from e


def lnd(port, path, body=None):
    request = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=None if body is None else json.dumps(body).encode())
    return urllib.request.urlopen(request, timeout=90)


def mine(blocks=1):
    bitcoin("generatetoaddress", blocks, bitcoin("getnewaddress"))


def start_server():
    log = open(f"{work}/server.log", "a")
    process = subprocess.Popen(["dotnet", server_dll], cwd=os.path.dirname(server_dll), stdout=log, stderr=log, env=os.environ | {
        "BTCPAY_NETWORK": "regtest", "BTCPAY_CHAINS": "btc", "BTCPAY_BIND": "127.0.0.1", "BTCPAY_PORT": "14142",
        "BTCPAY_DATADIR": f"{work}/data", "BTCPAY_PLUGINDIR": f"{work}/plugins",
        "BTCPAY_POSTGRES": "User ID=postgres;Host=127.0.0.1;Port=39372;Database=btcpayserver",
        "BTCPAY_BTCEXPLORERURL": "http://127.0.0.1:32838/",
        "BTCPAY_BTCLIGHTNING": "type=lnd-rest;server=http://lnd:lnd@127.0.0.1:35531/;allowinsecure=true",
        "BTCPAY_ALLOW-ADMIN-REGISTRATION": "true"})
    until("the server starts", lambda: urllib.request.urlopen(SERVER + "/api/v1/health", timeout=5).status == 200)
    return process


def prepare_coins():
    until("bitcoind", lambda: bitcoin("getblockchaininfo", wallet=None))
    bitcoin("createwallet", "outside", wallet=None)
    mine(110)
    merchant = until("the merchant's node", lambda: json.load(lnd(35531, "/v1/getinfo")))
    until("the customer's node", lambda: json.load(lnd(35532, "/v1/getinfo")))
    bitcoin("sendtoaddress", json.load(lnd(35532, "/v1/newaddress"))["address"], 1)
    mine(3)
    until("the customer's coins", lambda: int(json.load(lnd(35532, "/v1/balance/blockchain"))["confirmed_balance"]) > 0)
    lnd(35532, "/v1/peers", {"addr": {"pubkey": merchant["identity_pubkey"], "host": "merchant_lnd:9735"}, "perm": True})

    def open_channel():
        return json.load(lnd(35532, "/v1/channels", {"node_pubkey_string": merchant["identity_pubkey"],
                                                     "local_funding_amount": "10000000", "push_sat": "4000000"}))
    until("a channel is opened", open_channel, 60)
    mine(6)
    for port in (35531, 35532):
        until("the channel is active", lambda: any(c["active"] for c in json.load(lnd(port, "/v1/channels"))["channels"]))


def pay_lightning(invoice):
    for line in lnd(35532, "/v2/router/send", {"payment_request": invoice, "timeout_seconds": 60, "fee_limit_sat": "1000"}):
        status = json.loads(line)["result"]["status"]
        if status in ("SUCCEEDED", "FAILED"):
            return status
    return "no answer"


def order(store, bitcoins, method):
    invoice = api("POST", f"stores/{store}/invoices", {"amount": f"{bitcoins:.8f}", "currency": "BTC", "checkout": {"speedPolicy": "MediumSpeed"}})
    destination = next(m["destination"] for m in api("GET", f"stores/{store}/invoices/{invoice['id']}/payment-methods")
                       if m["paymentMethodId"] == method)
    return invoice["id"], destination


def settled(store, invoice):
    until("the invoice settles", lambda: api("GET", f"stores/{store}/invoices/{invoice}")["status"] == "Settled")


def deposits(method):
    return [bringin.shown(d) for d in list(bringin.state["deposits"].values()) if d["method"] == method]


def main():
    bringin.serve(f"{work}/cert.pem", f"{work}/key.pem")
    prepare_coins()
    print("coins and channel are ready", flush=True)
    server = start_server()
    api("POST", "users", {"email": WHO[0], "password": WHO[1], "isAdministrator": True})
    with sync_playwright() as p:
        try:
            use(p, server)
        except Exception:
            on_failure()
            raise


def use(p, server):
    browser = p.chromium.launch(channel="chrome")
    page = browser.new_page(viewport={"width": 1200, "height": 1000})

    def show(name):
        """Into the log, because the pictures are for whoever reads it."""
        picture = base64.b64encode(page.screenshot(full_page=True, type="jpeg", quality=45)).decode()
        for i in range(0, len(picture), 8000):
            print(f"PICTURE {name} {picture[i:i + 8000]}", flush=True)

    def sign_in():
        page.goto(SERVER + "/login")
        if not page.locator("#LoginButton").count():
            return  # still signed in
        page.fill("#Email", WHO[0])
        page.fill("#Password", WHO[1])
        with page.expect_navigation():
            page.click("#LoginButton")

    global on_failure
    on_failure = lambda: (print("at", page.url, page.inner_text("body")[:1500], flush=True), show("0-stopped"))

    # As a merchant would: the file is uploaded in the server settings.
    sign_in()
    page.goto(SERVER + "/server/plugins")
    page.set_input_files("#upload-plugin-file", plugin)
    with page.expect_navigation():
        page.locator("#upload-plugin-file").locator("xpath=ancestor::form").evaluate("form => form.submit()")
    server.terminate()
    server.wait(60)
    server = start_server()
    sign_in()

    store = api("POST", "stores", {"name": "Bakery", "defaultCurrency": "EUR"})["id"]
    api("POST", f"stores/{store}/payment-methods/BTC-CHAIN/wallet/generate",
        {"savePrivateKeys": True, "wordCount": 12, "scriptPubKeyType": "Segwit"})
    api("PUT", f"stores/{store}/payment-methods/BTC-LN", {"enabled": True, "config": {"connectionString": "Internal Node"}})
    here = f"{SERVER}/plugins/{store}/Bringin"

    def text():
        page.goto(here)
        return page.inner_text("main")

    def submit(button):
        with page.expect_navigation():
            page.click(button)
        return page.inner_text("main")

    save = "button[form=bringin-settings], .sticky-header button"
    check("Automatically convert your Bitcoin to euros." in text(), "the page opens after the upload and restart")
    show("1-connect")
    page.fill("#Form_ApiKey", "wrong")
    check("Invalid API key" in submit(save), "a wrong key is refused")
    page.fill("#Form_ApiKey", bringin.KEY)
    connected = submit(save)
    check("Connected." in connected and page.get_attribute("#Form_ApiKey", "placeholder") == "Connected to Test Bakery OÜ", "the key connects")
    check(page.is_checked("#Form_Enabled") and page.input_value("#Form_Threshold") == "2" and bringin.state["wallets"]["w1"]["verified"],
          "that switches it on from 2 euros, the wallet's signature is right")
    show("2-settings")
    page.evaluate("document.querySelector('#Form_Threshold').min = 0")
    page.fill("#Form_Threshold", "0")
    check("Enter an amount from 2" in submit(save), "less than 2 euros is refused")
    page.goto(here)
    check("Saved." in submit(save), "and it saves as it is")

    # The plugin has the onchain sender look every ten minutes. Once a minute here.
    processor = f"stores/{store}/payout-processors/OnChainAutomatedPayoutSenderFactory"
    check(api("GET", processor)[0]["intervalSeconds"] == 600, "the automatic senders are set up")
    api("PUT", processor + "/BTC-CHAIN", {"intervalSeconds": 60, "feeBlockTarget": 6})

    # Lightning
    invoice, destination = order(store, 0.002, "BTC-LN")
    check(pay_lightning(destination) == "SUCCEEDED", "a customer pays 0.002 BTC over Lightning")
    settled(store, invoice)
    until("Lightning becomes euros", lambda: [d for d in deposits("lightning") if d["status"] == "converted"])
    check([d["amountSats"] for d in deposits("lightning")] == [198_000], f"one Lightning transfer of 198000 sats: {deposits('lightning')}")
    until("the page says so", lambda: "Completed" in text())
    check(True, "the page says that the euros are there")

    # By the amount: both come in onchain, the small one leaves over Lightning.
    invoice, destination = order(store, 0.005, "BTC-CHAIN")
    bitcoin("sendtoaddress", destination, 0.005)
    mine(2)
    settled(store, invoice)
    until("500 euros go over Lightning", lambda: len([d for d in deposits("lightning") if d["status"] == "converted"]) == 2)
    check([d["amountSats"] for d in deposits("lightning")] == [198_000, 495_000] and not deposits("onchain"), "500 euros go over Lightning, although they came in onchain")
    invoice, destination = order(store, 0.02, "BTC-CHAIN")
    bitcoin("sendtoaddress", destination, 0.02)
    mine(2)
    settled(store, invoice)
    sent = until("the onchain transfer leaves", lambda: [d for d in deposits("onchain") if d["txid"]], 420)
    check(sent[0]["amountSats"] == 1_980_000, f"2,000 euros go onchain: {sent}")
    mine(2)
    until("onchain becomes euros", lambda: text().count("Completed") >= 3, 240)
    check(True, "the page says so for onchain too")
    show("4-transactions")

    # A restart repeats nothing.
    server.kill()
    server.wait(60)
    server = start_server()
    sign_in()
    time.sleep(75)
    payouts = api("GET", f"stores/{store}/payouts?includeCancelled=true")
    check(len(bringin.state["deposits"]) == 3 and len(payouts) == 3, f"nothing is sent twice after the server was killed: {[(x['state'], x['originalAmount'] if 'originalAmount' in x else x.get('amount')) for x in payouts]}")

    page.goto(here)
    check(page.input_value("#Form_Threshold") == "2" and page.is_checked("#Form_Enabled"), "the settings are still there")

    # A revoked key stops everything, and the page says why.
    bringin.state["revoked"] = True
    invoice, destination = order(store, 0.001, "BTC-LN")
    pay_lightning(destination)
    settled(store, invoice)
    until("the page tells", lambda: "revoked" in text(), 120)
    check(len(bringin.state["deposits"]) == 3 and "0.00100000 BTC" in text(), "with a revoked key the payment stays in the wallet, and the page says why")
    show("6-revoked")
    bringin.state["revoked"] = False
    until("it goes on by itself", lambda: len([d for d in deposits("lightning") if d["status"] == "converted"]) == 3)
    check(True, "it goes on by itself once the key works again")
    page.goto(f"{SERVER}/dashboard/{store}")
    page.goto(f"{SERVER}/stores/{store}")
    show("5-dashboard")
    page.goto(here)
    disconnected = submit('button[form=bringin-disconnect]')
    check("Disconnected." in disconnected, "disconnects")

    # A store with an onchain wallet only.
    store = api("POST", "stores", {"name": "Gallery", "defaultCurrency": "EUR"})["id"]
    api("POST", f"stores/{store}/payment-methods/BTC-CHAIN/wallet/generate",
        {"savePrivateKeys": True, "wordCount": 12, "scriptPubKeyType": "Segwit"})
    here = f"{SERVER}/plugins/{store}/Bringin"
    page.goto(here)
    page.fill("#Form_ApiKey", bringin.KEY)
    check("Connected." in submit(save) and page.is_checked("#Form_Enabled") and page.input_value("#Form_Threshold") == "950",
          "with an onchain wallet only it starts at 950 euros")
    page.fill("#Form_Threshold", "2")
    check("Onchain starts at €950." in submit(save), "and takes no less")
    show("7-only-onchain")
    server.terminate()


try:
    main()
except Exception as e:
    check(False, f"stopped: {e!r}")
finally:
    with open(f"{work}/server.log") as log:
        lines = [line for line in log if "ringin" in line or "Exception" in line or "crit" in line or "fail:" in line]
    print("server log:", "".join(lines[-60:]))
    print("asked:", {a: bringin.state["asked"].count(a) for a in dict.fromkeys(bringin.state["asked"])})
print(f"{len(failed)} failed")
sys.exit(1 if failed else 0)
