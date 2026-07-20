# Tradoshi Exporter — NinjaTrader 8 add-on

Free NinjaTrader 8 add-on that automatically syncs your executions to
[Tradoshi](https://tradoshi.com), a trading journal built around discipline and
risk management.

**Read-only.** The add-on only sends data. It can never place an order, move
funds or change anything in your account.

## Why an add-on?

NinjaTrader has no cloud API. Every official route in the futures space is billed
per trader (Tradovate API $25/month, TopstepX $14.50–29/month). So instead of
charging you for the connection, Tradoshi ships this small add-on: your own
NinjaTrader pushes your fills to your Tradoshi account, for free.

Because your NinjaTrader does the sending, **it has to be running** for syncing
to happen.

## Installation

1. **In Tradoshi**: `Import / Connect` → `+ Add an account` → `NinjaTrader` →
   `Auto-sync` → `Generate my NinjaTrader connection`.
   You get two downloads: this add-on, and a `tradoshi.txt` **already filled in**
   with your endpoint and your personal token.

2. **Close NinjaTrader**, then drop the two files:

   | File | Destination |
   |---|---|
   | `TradoshiExporter.cs` | `Documents\NinjaTrader 8\bin\Custom\AddOns\` |
   | `tradoshi.txt` | `Documents\NinjaTrader 8\` |

3. **Reopen NinjaTrader.** It compiles the add-on at startup, reads the config,
   subscribes to your accounts and sends your history once.

4. **Back in Tradoshi**, click `Sync`. From then on, every new execution flows in
   on its own.

> The add-on is dropped straight into `bin\Custom\AddOns\` rather than imported
> via `Tools → Import → NinjaScript Add-On…`, because that importer expects a
> `.zip` exported by NinjaTrader, not a source file.

Detailed guides with screenshots:
[English](https://tradoshi.com/en/help/connect-ninjatrader) ·
[Français](https://tradoshi.com/aide/connecter-ninjatrader)

## Configuration

`tradoshi.txt` is generated for you by the app, but you can also write it by
hand. It lives in `Documents\NinjaTrader 8\` and holds two lines:

```
url=https://<project>.supabase.co/functions/v1/ninjatrader-ingest
token=tsh_XXXXXXXXXXXX
```

Your token identifies your Tradoshi account. Keep it private. It is shown only
once in the app; if you lose it, delete the connection and create a new one.

## How it works

- Hooks `Account.ExecutionUpdate` on every account (`Account.All`), re-checking
  every 3s while the NinjaTrader connection settles.
- Each execution becomes
  `{executionId, instrument, side, qty, price, commission, time}` and is POSTed
  as `{executions:[...]}` with an `x-tradoshi-token` header.
- `instrument` is sent as `FullName` (e.g. `MES 09-24`). The root (`MES`) and the
  point value are resolved **on Tradoshi's side**, so there is nothing to
  configure here.
- Duplicate-safe: execution ids are remembered in-session **and** enforced unique
  server-side, so a restart or a replayed backfill inserts nothing new.
- Sends on a background `ThreadPool` thread with TLS 1.2 and timeouts. It never
  blocks NinjaTrader.

Fills are paired into round-trip trades (entry/exit, fees, net result) by
Tradoshi, using the same FIFO engine as its file import.

## Security

- Tradoshi never sees your NinjaTrader or broker credentials.
- The add-on holds no password: only the endpoint and your push token.
- Your token is never stored in clear text on our side, only a hash of it.
- Read-only by construction: the code contains no order-submission call.

The whole thing is ~250 lines of C#. Read it before you install it.

## Support

[contact@tradoshi.com](mailto:contact@tradoshi.com) · [tradoshi.com](https://tradoshi.com)
