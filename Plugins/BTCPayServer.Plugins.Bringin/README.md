# Bringin Off-ramp

Automatically converts the Bitcoin your store receives to euros on your Bringin account, personal or business.

## Set up

1. Install the plugin (BTCPay Server 2.5.0 or newer) and restart.
2. In Bringin, open **Integrations**, **BTCPay Server**, press **Enable** and copy the key.
3. In your store, open **Bringin** and paste the key. That switches it on.

## How it works

- **Threshold:** once this much has come in, it is converted. It starts at €2 and counts for
  each wallet.
- **Lightning or onchain:** each wallet sends only what it received. Lightning payments go over Lightning, onchain
  payments onchain. A single Lightning payment above €950 stays in your wallet.
- **Fees:** 1% stays in your wallet for network fees. A small onchain transfer costs more than that. The rest of the fee
  comes from what else is in the wallet, or from the transfer itself. A higher threshold means fewer transfers.
- **Automatic payouts:** each transfer is a normal payout, which you see under **Payouts**. Connecting turns on automatic
  payouts, so other approved payouts of the store are sent too. They stay on when you disconnect.

## Good to know

- Use your own Lightning node and a hot wallet (Native SegWit or legacy, one key). A node that several businesses share,
  or a service that holds your Bitcoin, does not work.
- If the store has a hot wallet, its public key is shared with Bringin and it signs one message, to show that the wallet
  is yours. With the public key Bringin can see the balance and payments of that wallet, but not spend from it.
- Payments from before you enabled it stay in your wallet. Refunds are not taken into account.
- If you change the wallet of the store, save the settings again. What is waiting is then sent from the new wallet.
- If a transfer fails, the Bitcoin stays in your wallet and is tried again.

## Coming from version 1

Connect the store with a new API key. Until then payments stay in your wallet as Bitcoin.
