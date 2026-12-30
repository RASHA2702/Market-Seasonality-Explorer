# The wallet's app

The app with which a person keeps money in one country and spends it in another. [docs/wallet.md](../docs/wallet.md) says what it is for,
what works today and what comes next. **Test money and made-up people only:** it opens a wallet in the gateway's sandbox, and says so on every screen.

It is one app, made with [Flutter](https://flutter.dev), for Linux and the web today and for Android, iPhone, Windows and Mac later.

## Run it

1. Get Flutter in the version the app is made with, and put it on the `PATH`:

   ```bash
   app/get-flutter.sh "$HOME/flutter"
   ```

   ```bash
   export PATH="$HOME/flutter/bin:$PATH"
   ```

2. On Linux, get what the app is built with (Ubuntu and Debian):

   ```bash
   sudo apt-get install clang cmake ninja-build pkg-config libgtk-3-dev
   ```

3. Start the gateway as in [Run it locally](../README.md#run-it-locally). Then start the app:

   ```bash
   cd app && flutter run -d linux
   ```

## Run it in a browser

A browser gets the app from the gateway, at `/wallet/`. The container image has it ([Run it in containers](../README.md#run-it-in-containers-behind-https)).
Without containers, get Flutter as in step 1 above and build the app for browsers:

```bash
(cd app && flutter build web --release --wasm --no-web-resources-cdn --base-href /wallet/)
```

Then tell the gateway where it is when you start it, and open <http://127.0.0.1:5080/wallet/>:

```bash
Gateway__Wallet__AppFolder="$PWD/app/build/web" ASPNETCORE_URLS=http://127.0.0.1:5080 dotnet run --project src/FiatCryptoGateway.Api
```

`--no-web-resources-cdn` makes everything the app needs a part of it. Without it the app would ask one of Google's servers for its drawing engine, which the
gateway does not let a page of its own do.

## Which gateway it asks

The app asks the gateway at `http://127.0.0.1:5080`. For another one, add `--dart-define=WALLET_SERVER=https://gateway.example`. It has to be
`https`, except on this computer. In a browser the app asks the gateway that the page came from, and no other.

## Test it

```bash
cd app && flutter analyze && flutter test
```

The tests use the app as a person does, on the smallest phone, a phone and a computer, in light and dark and with large letters, against a
stand-in for the gateway that keeps its rules (`test/pretend_gateway.dart`). They need neither a gateway nor a network.

## How it is made

| Folder | What is in it |
|---|---|
| `lib/data/` | What the app knows: amounts, the wallet and whose it is, payments by card, and how to ask the gateway. Nothing here draws anything. |
| `lib/ui/` | What a person sees: signing up and in, the wallet, the pages for a passport and a visa, for adding money with a card and for sending it back, the sheet that pays a shop, the list, and the look. |
| `web/`, `linux/` | What a browser and Linux need around the app. `web/page.js` hides from screen readers and the keyboard what Flutter keeps on the page for password managers. |
| `fonts/` | [Anek Latin](https://github.com/EkType/Anek) by Ek Type, Mumbai, under the SIL Open Font License (`fonts/OFL.txt`), unchanged. |

- **The gateway decides.** The app never works out a balance. After every movement it reads the wallet and the list again.
- **Amounts are whole numbers of the smallest unit** (paise), and go to the gateway as text. No amount is ever a floating-point number.
- **It never guesses.** If no answer comes to a payment, the app says that it does not know, and lets a person only try the same payment again.
  That has the same `Idempotency-Key`, so it is made once. Whoever closes the sheet instead can pay again only after the app has read the wallet
  and so shows what became of the first payment. Adding money with a card and sending it back are offers first, and the gateway knows each by its ID. So
  asking once more is always about the same one, and no other card can be entered before it is known what became of the first.
- **What opens the wallet stays in memory.** It is gone when the app is closed, and no file or browser storage holds it. After 30 minutes in which nobody
  touched or typed anything the app signs out by itself, and forgets what was in the wallet.
- **Only made-up people can use it.** An address that could be somebody's, a passport or a visa that is not a test one, and a card that is not on the list of test cards
  are refused in the app before they are sent anywhere (`lib/data/test_people.dart`, `lib/data/card_details.dart`). The gateway's sandbox refuses them too.
- **What is typed about a card** goes to the gateway and nowhere else, and is gone with the page that asked for it. The fields tell the browser neither to keep it nor to
  offer a real card, and so do those for an amount, a passport and a visa.
- **It asks nobody but the gateway.** The font is part of the app, and nothing is loaded from or reported to anybody else.
- **Everybody can use it:** with a keyboard, with a screen reader, with letters twice as large, on a phone 320 points wide, and without movement
  if the device asks for that.
