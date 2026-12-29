import 'package:flutter/foundation.dart';
import 'package:flutter/semantics.dart';
import 'package:flutter/services.dart';
import 'package:http/http.dart' as http;
import 'package:material_ui/material_ui.dart';

import 'data/wallet_api.dart';
import 'data/wallet_model.dart';
import 'data/wallet_server.dart';
import 'ui/away.dart';
import 'ui/keyboard_focus.dart';
import 'ui/look.dart';
import 'ui/wallet_page.dart';

void main() {
  final server = walletServer(configured: const String.fromEnvironment('WALLET_SERVER'), inBrowser: kIsWeb, page: Uri.base);
  LicenseRegistry.addLicense(
    () => Stream.fromFuture(rootBundle.loadString('fonts/OFL.txt').then((text) => LicenseEntryWithLineBreaks(const ['Anek Latin'], text))),
  );
  runApp(WalletApp(model: WalletModel(WalletApi(server, http.Client()))));
  if (kIsWeb) {
    // Flutter draws the page itself. This also describes it to the browser from the start, for screen readers and for tests.
    SemanticsBinding.instance.ensureSemantics();
  }
}

class WalletApp extends StatelessWidget {
  const WalletApp({required this.model, this.now = DateTime.now, super.key});

  final WalletModel model;
  final DateTime Function() now;

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'Test wallet',
    debugShowCheckedModeBanner: false,
    theme: walletTheme(Brightness.light),
    darkTheme: walletTheme(Brightness.dark),
    builder: (context, app) => ListenableBuilder(
      listenable: model,
      builder: (context, app) => Away(after: model.idle, onAway: () => model.signOut(away: true), child: app!),
      child: KeyboardFocus(child: app!),
    ),
    home: WalletPage(model: model, now: now),
  );
}
