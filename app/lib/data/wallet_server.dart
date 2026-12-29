/// Where the gateway is that keeps the wallets.
///
/// In a browser it is where the page came from. Anywhere else it is this computer, unless the app was built with another address
/// (`--dart-define=WALLET_SERVER=https://…`). What opens a wallet travels with every request, so it never leaves this computer unencrypted.
Uri walletServer({required String configured, required bool inBrowser, required Uri page}) {
  final address = Uri.tryParse(configured.isNotEmpty ? configured : (inBrowser ? page.origin : 'http://127.0.0.1:5080'));
  if (address == null ||
      !address.isAbsolute ||
      address.host.isEmpty ||
      address.userInfo.isNotEmpty ||
      address.hasQuery ||
      address.hasFragment ||
      !(address.path.isEmpty || address.path == '/')) {
    throw ArgumentError.value(configured, 'WALLET_SERVER', 'must be an address such as https://pay.example.com');
  }
  if (!(address.isScheme('https') || (address.isScheme('http') && _isThisComputer(address.host)))) {
    throw ArgumentError.value(configured, 'WALLET_SERVER', 'must start with https:// unless it is this computer');
  }
  return address.replace(path: '/');
}

bool _isThisComputer(String host) => host == 'localhost' || host == '::1' || RegExp(r'^127(\.\d{1,3}){3}$').hasMatch(host);
