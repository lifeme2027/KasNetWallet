# Requests to NKaspa (from KasNet Wallet)

Now pinned to NuGet `NKaspa` **0.1.14-alpha** (commit `6ec394e034ac0445e14677c7801acdc075be59bf`). That package is not on nuget.org yet. The previous pin is NuGet `NKaspa` 0.1.13-alpha (tip `b4542a062f4b70ad4cbf28deeacedae10a472b42` / tag `v0.1.13-alpha`; previously 0.1.12-alpha / tag `v0.1.12-alpha` at `ed9d5072f4f84cb2fcfc8b988628a145a05d5cab`).

**Resolved at 5c49251:** R1, R6, R9, R10, R11. **Resolved in NKaspa 0.1.13-alpha:** R2, R3, R4, R5, R7, R8. **Resolved in NKaspa 0.1.14-alpha:** R12. The wallet does not modify NKaspa. It still clamps a node fee estimate up to the library floor, redacts logs, and keeps a Refresh button. Those are wallet checks on top of the library, not stand-ins for a missing API. `IWalletNode.WatchUtxosAsync` forwards `NotifyUtxosChangedAsync`. `HdAccount.FromMnemonic` uses the span mnemonic and passphrase overloads and clears its own copies. Script spends pass 32-byte Schnorr auxiliary randomness through when the caller supplies it. `SignPersonalMessage` passes `noAuxRand` through `PersonalSignOptions`.

| # | Area | Observation | Wallet workaround | Proposed change |
|---|------|-------------|-------------------|-----------------|
| R1 ✅ resolved at 5c49251 (`Mnemonic.Parse` throws on bad checksum; `DeriveSeed` throws unless `allowInvalidChecksum`) | BIP39 | `new Mnemonic(string)` accepts a bad checksum (only sets `IsValidChecksum`). An import with a typo would silently derive a different wallet. | `MnemonicService.Normalize` throws when `!IsValidChecksum`. | Add `Mnemonic.ParseValidated` (additive, non-breaking): `patches/0001-mnemonic-parse-validated.diff` (`git apply --check` passes). |
| R2 ✅ resolved in 0.1.12-alpha / kept in 0.1.13-alpha (`MassPolicy.ForNetwork`, `MinimumRelayFeeRate`) | Fees | Floor is 100 sompi/gram after Toccata and 1 before; `SendEstimatedFees` throws below it. Node `getFeeEstimate` can return a lower rate. | The wallet reads the library floor and shows that fee before confirmation. | Done in NKaspa. |
| R3 ✅ resolved in 0.1.13-alpha | Secrets | `DeriveExtKey` and `Mnemonic` were string-only. | `HdAccount.FromMnemonic` now uses the span overloads and clears its copies. Wordlist strings still cannot be wiped. | Done in NKaspa. |
| R4 ✅ resolved in 0.1.11-alpha (`NotifyUtxosChangedAsync`) | RPC | The old client had no UTXO subscription. | `WrpcWalletNode.WatchUtxosAsync` subscribes. Refresh remains a user action. | Done in NKaspa. |
| R5 ✅ resolved in 0.1.13-alpha (`SetSchnorrAuxRand`, `SignInput` aux) | Signing | Schnorr aux randomness in an ordinary send stays random, so those signature bytes are not a test vector. The transaction id still excludes them. | `ScriptLock.BuildSpendAll` passes a 32-byte aux when the caller supplies one. | Done in NKaspa. |

## R6 — wRPC timeouts / reconnect

**✅ Resolved at 5c49251:** `KaspaWebSocketOptions` (Connect/RequestTimeout, AutoReconnect, MaxMessageBytes 16 MiB), `State`/`StateChanged`/`Reconnected`. Wallet passes its timeout and explicit 16 MiB cap; AutoReconnect stays off because `ResilientWalletNode` re-checks the network id after reconnect.
`KaspaWebSocketChannel` only accepts a CancellationToken; it has no timeout, keep-alive, or reconnect. Wallet workaround: `Core/Rpc/ResilientWalletNode`. Request: an optional `RequestTimeout`, a reconnect hook, and a `State` event.

## R7 — History / subscriptions

**✅ Resolved in 0.1.11-alpha, adopted in wallet 0.13.0:** `NotifyUtxosChangedAsync` and `NotifyVirtualDaaScoreChangedAsync` exist. The wallet exposes UTXO changes through `WatchUtxosAsync`. There is still no address-history helper. Outgoing history stays in `Core/Tracking/TxTracker`.

## R8 — Secret leakage surface

**✅ Resolved in 0.1.10-alpha / 0.1.12-alpha:** `ToString` and default JSON are redacted. Plaintext leaves only through `ToPhrase`, `ExportXprv`, and `Reveal`. `Mnemonic` is not `IDisposable`; the 0.1.13-alpha span overloads are the wipe path. The wallet redactor stays as a second layer.
`ExtKey.ToString()` returns the xprv, and `Mnemonic` keeps its words as strings and is not IDisposable. Request:
- `ToString()` on secret types should return a redacted value, with an explicit `ToWif()`/`ExportXprv()` instead.
- `Mnemonic` should implement IDisposable, or accept a span input.

Wallet workaround: `SecretRedactor` on every log line, and the wallet never calls ToString on keys.

## R9 — Toccata activation per network

**✅ Resolved at 5c49251:** `Network.IsToccataActive(daaScore)` / `MassPolicyAt(daaScore)`, `TransactionBuilder(Network, MassPolicy)`; testnet-10 is active. Wallet uses the node's virtual DAA score (auto mode).
`TransactionBuilder(network, toccataActive)` leaves activation to the caller, and all built-in networks publish the post-Toccata limits. Request: per-network activation metadata, e.g. a DAA score, or `Network.IsToccataActive(daaScore)`. Wallet workaround: `MassPolicy` in settings.

## R10 — Strict mnemonic parsing + secret-safe ToString/JSON (from testcases/nkaspa-linux-report.md NL-010/021/070/072/074). Owner: local1 will fix in NKaspa.

**✅ Resolved at 5c49251:** NFKD/case-insensitive parsing, zero-width stripped, `Words` is `IReadOnlyList`, `ToPhrase()`/`ExportXprv()` for raw export, secret-safe `ToString`, default `JsonSerializer` throws on Key/ExtKey/Mnemonic. Wallet still REJECTS zero-width characters instead of stripping them.


- NL-010 (critical): `new Mnemonic(string)` does not throw on a bad checksum. Request: a strict `Mnemonic.Parse`/ctor that throws `FormatException`. This extends R1; see patch 0001.
- NL-021: `Mnemonic.Words` is a writable `string[]`, and `IsValidChecksum` is cached at construction. Request: make it `IReadOnlyList<string>`.
- NL-070/072: `ExtKey.ToString()` returns the full kprv/ktrv and `Mnemonic.ToString()` returns every word. Request: return a redacted value, with explicit `ExportXprv()`/`ToPhrase()`.
- NL-074: `JsonSerializer.Serialize(Mnemonic)` outputs the words. Request: a refusing converter, as `Key` already has.
- Wallet-side mitigation (done):
  - `MnemonicService.Normalize` hard-rejects bad word counts, unknown words (with position), and bad checksums.
  - `SecretText`/`HdAccount` return `[REDACTED]` from ToString and refuse JSON.
  - Core never calls ToString on Mnemonic/ExtKey/Key; a test guards this.
  - The log redactor runs on every log line.

## R11 — Change silently burned when a change output would exceed the mass limit (retest N4)

**✅ Resolved at 5c49251:** change is folded only if ≤ max(MinimumChange, `MaxFoldedChange` = 0.1 KAS) and ≤ 100× the no-change fee; otherwise `BuildTransaction` throws. `ChangeFolded`/`FoldedChange` are exposed. Wallet still blocks any fold ≥ MinimumChange and asks for acknowledgement of smaller folds.


`TransactionBuilder.Materialize`: when adding the change output makes the tx exceed `MaximumMass`/`MassLimits`, the **whole change** is added to the fee (`fee += change`), even when change ≥ `MinimumChange`. Observed: tn10, 0.1 KAS from one 50 KAS UTXO at 150 sompi/gram → ~49.9 KAS fee.
Request: throw (e.g. `ChangeExceedsMassLimitException`) or expose a flag, and never fold change ≥ `MinimumChange` silently; also expose the "folded change" amount on the built result.
Wallet workaround (done): after building, compute expected fee from `MassCalculator.Calculate` at the chosen rate; if change == 0 and fee − expected ≥ `MinimumChange` the transfer is blocked; smaller folds get one extra-input retry, then a warning that must be acknowledged.

## R12 — Personal-message no_aux_rand

**✅ Resolved in 0.1.14-alpha:** `PersonalMessage.SignMessage(Key, string, bool noAuxRand)`. True signs with 32 zero auxiliary bytes. rust-secp256k1 0.29 `sign_schnorr_no_aux_rand` passes a null pointer, and that secp256k1 defines the null pointer as the tagged hash of 32 zero bytes. The signature matches rusty-kaspa test case 0. The wallet calls it from `SignPersonalMessage(message, PersonalSignOptions)`. The parameterless method still draws fresh bytes.

