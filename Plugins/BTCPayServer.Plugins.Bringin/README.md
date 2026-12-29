# Bringin: Bitcoin to euros

Turns the Bitcoin a store receives into euros on the merchant's Bringin business account, automatically.

## Set up

1. Install the plugin (BTCPay Server 2.5.0 or newer) and restart.
2. In Bringin, open your business account and create an API key. The key can only bring money in, works only
   from your server's IP address, expires, and can be revoked at any time.
3. In your store, open **Bringin**, paste the key and choose what is turned into euros.

Saving also switches on BTCPay Server's automated payout sending for the store.

## How it works

- Every settled payment is noted once. When the threshold is reached (0: at once), whole payments are grouped
  into one transfer, minus a small reserve for network fees.
- Bringin gives an invoice or address, already declared as a payment from your own wallet. BTCPay Server pays it with
  a normal payout, which you see under **Payouts**. The euros follow within minutes.
- **Lightning:** up to 950 euros per transfer. One payment is never split, so a single larger one stays in your wallet.
- **Onchain:** from 950 euros. The store's hot wallet is verified as yours once, with one signed message.
- If something fails, the payments stay in your wallet and are tried again. Before that Bringin is asked whether the
  first payment arrived, and a payment with a transaction is never repeated. You get a notification when it needs you.

## What it does not do

- It does not use a Lightning node that several businesses share, or a service that holds the Bitcoin for you:
  payments are declared as coming from your own wallet, and you confirm that on the page. For the server's own node a
  server admin has to confirm it, and has to be a member of the store.
- It does not follow refunds: what a customer paid is forwarded even when you pay it back later from the wallet.
- Onchain forwarding does not work with watch-only, multisig, Taproot or wrapped SegWit wallets.
- Payments from before you switched it on stay in your wallet.

## Coming from version 1

Version 2 uses Bringin's new API. Connect the store again with a new key. Until then payments stay in your wallet.
Payouts that version 1 created are still sent by BTCPay Server. An amount version 1 had collected but not sent is in
your wallet and is not forwarded.
