# Bringin Off-ramp

Automatically converts the Bitcoin your store receives to euros on your Bringin account, personal or business.

## Set up

1. Install the plugin (BTCPay Server 2.5.0 or newer) and restart.
2. In Bringin, open **Integrations**, **BTCPay Server**, press **Enable** and copy the key.
3. In your store, open **Bringin**, paste the key and set a threshold.

## How it works

- **Threshold:** once this much has come in, it is converted. 0 converts every payment.
- **Lightning or onchain:** up to €950 goes over Lightning, larger amounts onchain. Without Lightning everything goes
  onchain, from €950. You can turn Lightning off under **More options**.
- **Fees:** 1% stays in your wallet for network fees.
- Each transfer is a normal payout, which you see under **Payouts**.

## Good to know

- Use your own Lightning node and a hot wallet (Native SegWit or legacy, one key). A node that several businesses share,
  or a service that holds your Bitcoin, does not work.
- Payments from before you enabled it stay in your wallet. Refunds are not taken into account.
- If a transfer fails, the Bitcoin stays in your wallet and is tried again.

## Coming from version 1

Connect the store with a new API key. Until then payments stay in your wallet as Bitcoin.
