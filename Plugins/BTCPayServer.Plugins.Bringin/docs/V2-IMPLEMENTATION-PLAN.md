# Bringin Plugin V2 - Direct-to-Bank Off-ramp Implementation Plan

## Context

The current Bringin plugin (V1) uses the **debit card top-up flow** (`POST /api/v0/offramp/order`). When a merchant receives BTC, the plugin creates a one-time order, gets a temporary BOLT11 invoice or on-chain address, creates a payout, and the EUR lands in the merchant's **Bringin EUR account** (debit card balance). The merchant must then manually withdraw to their bank.

The Bringin API supports a superior flow via **Bringin Link** (`POST /api/v0/bringin-link`) — permanent standing orders that link a Lightning Address or on-chain address directly to a bank account (IBAN). Once active, any BTC sent to the permanent address auto-converts to EUR and deposits via SEPA to the merchant's bank. No per-order API calls needed.

**Goal:** Add "Direct to Bank" mode using Bringin Link connections, while preserving the existing V1 flow as a fallback.

---

## Architectural Decision: Native API vs Connect Widget

**Decision: Native API integration (not the Connect Widget at connect.bringin.xyz).**

### Rationale

1. **Merchants already have per-user API keys** from V1 onboarding — they can call Bringin Link API directly
2. **The OTP flow is simple** — just 4 API calls + a text input — not complex enough to justify an iframe widget
3. **BTCPay Blazor components don't use JS interop** (confirmed: no IJSRuntime usage in existing .razor files) — adding an iframe widget would break the established pattern
4. **Full control** over UX, error handling, retry logic within existing Blazor component
5. **The Connect Widget** is designed for multi-user platforms, not single-merchant BTCPay stores

### Critical Discovery

BTCPay already supports `LNURLPayClaimDestinaton` for Lightning Address payouts (used by Prism and MicroNode plugins). This means the plugin can send payouts directly to a permanent Lightning Address like `user@bringin.xyz` — **no BOLT11 resolution needed**. This dramatically simplifies the payout flow.

---

## Phase 1: Data Model & API Client Extensions

**Goal:** Extend the settings model and HTTP client to support Bringin Link connections.

### 1.1 Extend `BringinStoreSettings` (BringinService.cs)

Add new fields to the existing settings class:

```
BringinStoreSettings:
  + OfframpMode: enum { BringinAccount, DirectToBank }
    - Default: BringinAccount for existing stores, DirectToBank for new
  + BankDetails: BankAccountDetails?  (null = not configured)

BankAccountDetails (new nested class):
  + Iban: string
  + Bic: string
  + BeneficiaryName: string

PaymentMethodSettings (extend existing):
  + ConnectionId: string?            // Bringin Link ID (UUID)
  + ConnectionStatus: string?        // INITIATING, PENDING, ACTIVE, FAILED, EXPIRED, INACTIVE
  + PermanentAddress: string?        // On-chain deposit address OR Lightning Address
  + LnAddressUsername: string?       // Lightning address prefix (for LN method only)
  + ChallengeId: string?             // For OTP confirmation (transient, cleared after ACTIVE)
  + ChallengeExpiresAt: DateTimeOffset?  // OTP expiry
```

**Backward compatibility:** All new fields are nullable with defaults. Existing V1 settings deserialize without issues. `OfframpMode` defaults to `BringinAccount` when null (preserving V1 behavior).

### 1.2 Add Bringin Link Endpoints to `BringinClient.cs`

**New methods:**

| Method | HTTP | Endpoint |
|--------|------|----------|
| `CreateConnection()` | POST | `/api/v0/bringin-link` |
| `GetConnection(id)` | GET | `/api/v0/bringin-link/{id}` |
| `ListConnections()` | GET | `/api/v0/bringin-link` |
| `ConfirmConnection()` | POST | `/api/v0/bringin-link/confirm` |
| `ResendOtp()` | POST | `/api/v0/bringin-link/resend-otp` |
| `CancelConnection(id)` | POST | `/api/v0/bringin-link/{id}/cancel` |
| `ConfirmCancellation()` | POST | `/api/v0/bringin-link/{id}/cancel/confirm` |

**New DTOs:**

```
CreateConnectionRequest:
  name: string
  type: "CRYPTO_TO_FIAT"
  subtype: "LN" | "ONCHAIN"
  sourceCurrency: "BTC"  (for ONCHAIN)
  lnAddress: string       (for LN — just the username prefix)
  beneficiary: { iban, bic, name }

CreateConnectionResponse:
  bringinLink: { id, name, type, subtype, status }

GetConnectionResponse:
  bringinLink: { id, status }
  standingOrder: { status, challengeId, challengeExpiresAt }
  lnAddress: string?
  depositAddress: string?

ConfirmConnectionRequest:
  challengeId: string
  verificationCode: string

CancelConnectionResponse:
  immediate: bool?
  challengeId: string?
  dateExpires: string?
```

### 1.3 Files Modified

- `BringinService.cs` — settings model extensions
- `BringinClient.cs` — new API methods + DTOs

### 1.4 Testing

- Build compiles cleanly
- Existing V1 settings deserialize correctly
- New BringinClient methods construct correct HTTP requests (verify against dev.bringin.xyz)

---

## Phase 2: Connection Creation Flow

**Goal:** UI and backend logic for creating Bringin Link connections (IBAN entry + OTP verification).

### 2.1 Extend Edit Mode in `BringinWidget.razor`

New setup section when `OfframpMode == DirectToBank`:

**Step 1 — Mode Selection** (shown after API key is valid):
- Radio buttons: "Bringin Account (debit card)" vs "Direct to Bank (SEPA)"
- Selecting "Direct to Bank" reveals bank details form

**Step 2 — Bank Details Entry:**
- IBAN input (text, validated format)
- BIC input (text, optional — some SEPA transfers work without)
- Account Holder Name input (text, required)
- LN Address Username input (text, for Lightning connection)
  - Validated: 3-30 chars, lowercase alphanumeric + `_`/`-`
- "Create Connection" button

**Step 3 — OTP Verification** (shown after connection enters PENDING status):
- Display: "SMS verification code sent to your phone"
- 6-digit OTP input field
- "Confirm" button → calls `POST /bringin-link/confirm`
- "Resend Code" button → calls `POST /bringin-link/resend-otp`
- Display expiry countdown (30-minute window)
- Handle EXPIRED → show "Code expired, please create a new connection"

**Step 4 — Connection Active:**
- Show success state
- Display permanent Lightning Address and/or on-chain deposit address
- Auto-save settings with connection details

### 2.2 Add Connection Logic to `BringinService.cs`

New methods:
- `CreateConnection(storeId, PayoutMethodId)` — calls BringinClient, stores ConnectionId
- `PollConnectionStatus(storeId, PayoutMethodId)` — polls GET /bringin-link/{id}
- `ConfirmConnection(storeId, PayoutMethodId, otp)` — calls confirm endpoint
- `ResendOtp(storeId, PayoutMethodId)` — calls resend endpoint

**Polling strategy:** Blazor component calls `PollConnectionStatus` every 2-3 seconds while in INITIATING state. Once PENDING, shows OTP input. Similar to existing `FetchBalanceAndRate` polling pattern.

### 2.3 Pre-flight: List Existing Connections

Before creating a new connection, call `GET /api/v0/bringin-link`:
- ACTIVE for same IBAN → reuse it, store addresses
- PENDING → resume OTP flow
- INITIATING → poll for status change
- No match → safe to create new
- Prevents `409 DUPLICATE_*` errors

### 2.4 Files Modified

- `BringinWidget.razor` — new UI sections for bank details, OTP, mode selection
- `BringinService.cs` — new connection management methods

### 2.5 Testing

- Load plugin in BTCPay dev instance
- Enter bank details, create connection against dev.bringin.xyz
- Verify OTP flow works end-to-end
- Test edge cases: expired OTP, invalid IBAN, duplicate connection
- Test canceling edit mode during connection creation

---

## Phase 3: Payout Flow Refactor

**Goal:** When a Bringin Link connection is ACTIVE, use the permanent address for payouts instead of per-order API calls.

### 3.1 Modify `CheckIfNewPayoutsNeeded` (BringinService.cs)

**V1 flow (BringinAccount mode) — unchanged:**
1. Balance >= threshold → call `CreateOrder()` → get temp invoice/address → create payout

**V2 flow (DirectToBank mode) — new:**
1. Balance >= threshold → use stored `PermanentAddress` directly → create payout
2. **No API call to Bringin** — the permanent address handles auto-conversion
3. For Lightning: use `LNURLPayClaimDestinaton(permanentLnAddress)`
4. For On-chain: use `AddressClaimDestination(permanentDepositAddress)`

### 3.2 Modify `CreateOrder` method

Add DirectToBank branch that:
- Reads `PermanentAddress` from method settings
- Validates connection is ACTIVE
- Creates `LNURLPayClaimDestinaton` or `AddressClaimDestination` directly
- Skips the `PlaceOrder` API call entirely
- Falls through to existing V1 logic for BringinAccount mode

### 3.3 Minimum Amount Validation

Bringin Link deposit limits:
- Lightning: 500 - 500,000 sats
- On-chain: 10,000 - 10,000,000 sats

Validate before creating payouts in DirectToBank mode.

### 3.4 Files Modified

- `BringinService.cs` — `CheckIfNewPayoutsNeeded()`, `CreateOrder()`

### 3.5 Testing

- Configure store with DirectToBank + ACTIVE connections
- Create test invoice, let it settle
- Verify payout uses permanent address (not temp Bringin order)
- Verify Lightning payout uses `LNURLPayClaimDestinaton`
- Verify on-chain uses `AddressClaimDestination`
- Test minimum amount enforcement
- Test V1 BringinAccount mode still works unchanged

---

## Phase 4: Connection Management & Dashboard

**Goal:** Show connection status, bank details, and management controls in dashboard.

### 4.1 Update View Mode in `BringinWidget.razor`

When `OfframpMode == DirectToBank`:

**Connection Status Section:**
- Per-method status badge: ACTIVE (green), PENDING (yellow), FAILED (red)
- LN: show Lightning Address (`username@bringin.xyz`)
- On-chain: show deposit address (truncated with copy)
- Masked IBAN: `DE89****3000`
- Beneficiary name

**Balance & Threshold Section** — existing, unchanged

**Actions:**
- "Disconnect" → cancellation flow (with OTP if required)
- "Change Bank Details" → edit mode, new connection

### 4.2 Connection Health Check on Startup

In `BringinService.StartAsync()`:
- Verify ACTIVE connections via `GET /bringin-link/{id}`
- Update local state if connection became INACTIVE/FAILED
- Log warnings for unhealthy connections

### 4.3 Files Modified

- `BringinWidget.razor` — dashboard display updates
- `BringinService.cs` — startup health check

### 4.4 Testing

- Dashboard shows correct connection status
- Masked bank details display correctly
- Disconnect flow works
- Startup health check handles stale connections

---

## Phase 5: Polish, Migration & Edge Cases

### 5.1 Version Bump

Update `BTCPayServer.Plugins.Bringin.csproj` version: `1.0.6` → `2.0.0`

### 5.2 Settings Migration

- Existing V1 stores: `OfframpMode` = null → defaults to `BringinAccount`
- No data migration needed — null-safe defaults
- Existing balance/threshold/payout tracking continues working

### 5.3 README Update

- Document both modes
- Update setup instructions for Direct to Bank flow
- Document bank detail requirements

### 5.4 Edge Cases

| Scenario | Handling |
|----------|----------|
| Connection EXPIRED during edit | Prompt re-creation |
| Bringin API error during creation | Surface error, allow retry |
| LN address taken (409) | Prompt different username |
| Invalid IBAN format | Client-side validation before API call |
| OTP resend spam | Cooldown enforcement |
| Cancellation requires OTP | Show cancel OTP flow |
| Payout to permanent address fails | Re-check connection status |
| V1 user switches to DirectToBank | Preserve existing balance tracking |

### 5.5 Files Modified

- `BTCPayServer.Plugins.Bringin.csproj` — version bump
- `README.md` — documentation update

### 5.6 Testing

- Full E2E: configure → receive payment → auto-payout → verify SEPA delivery
- V1 → V2 migration (existing stores keep working)
- All error paths
- Mode switching (BringinAccount ↔ DirectToBank)

---

## File Summary

| File | Changes |
|------|---------|
| `BringinService.cs` | Settings model, connection methods, payout refactor, health check |
| `BringinClient.cs` | 7 new API methods, 6+ new DTOs |
| `BringinWidget.razor` | Mode selector, bank details form, OTP flow, connection status |
| `BringinController.cs` | Possibly extend for connection webhooks (TBD) |
| `BTCPayServer.Plugins.Bringin.csproj` | Version bump to 2.0.0 |
| `README.md` | Updated documentation |

## Key Dependencies

- `LNURLPayClaimDestinaton` — BTCPay core, used in Prism plugin
- `LNURL.LNURL.ExtractUriFromInternetIdentifier()` — validates Lightning Addresses
- Bringin Link API docs: https://docs.bringin.app/guides/connection-integration
- Dev environment: `https://dev.bringin.xyz` (API), `https://dev-app.bringin.xyz` (dashboard)
