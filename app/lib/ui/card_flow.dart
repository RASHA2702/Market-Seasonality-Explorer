import 'dart:async';

import 'package:material_ui/material_ui.dart';

import '../data/card_money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'bank_code_page.dart';
import 'card_end_page.dart';
import 'card_page.dart';
import 'form_parts.dart';
import 'words.dart';

/// Opens what a payment by card needs next in place of the page that [context] is in. When the money is in the wallet, that is shown.
void goOnWith(BuildContext context, WalletModel model, TopUp topUp) {
  if (!(ModalRoute.isCurrentOf(context) ?? false)) {
    return; // whoever went back to their wallet finds it there
  }
  if (topUp.status == TopUpStatus.added) {
    sayDone(ScaffoldMessenger.of(context), 'Added ${topUp.amount}.');
    leaveForTheWallet(context);
    return;
  }

  model.hasRead(topUp);
  forgetWhatWasTyped(); // the bank's code
  unawaited(
    Navigator.pushReplacement(
      context,
      MaterialPageRoute<void>(
        builder: (_) => switch (topUp.status) {
          TopUpStatus.offered => CardPage(model: model, offer: topUp),
          TopUpStatus.awaitingCode => BankCodePage(model: model, topUp: topUp),
          _ => CardEndPage(model: model, topUp: topUp),
        },
      ),
    ),
  );
}

/// Lets another card pay the same instead, in place of the page that [context] is in. Says why if it cannot.
Future<String?> useAnotherCard(BuildContext context, WalletModel model, TopUp topUp) async {
  try {
    final offer = await model.offerTopUp(topUp.amount, topUp.charged.asset);
    if (context.mounted) {
      goOnWith(context, model, offer);
    }
    return null;
  } on WalletProblem catch (problem) {
    if (problem is Refused && problem.settlesEarlierTries) {
      await model.refresh(); // the gateway knows more than was read here
    }
    if (context.mounted && model.wallet?.person.hurdle != null) {
      leaveForTheWallet(context); // it says why
    }
    return sayProblem(problem);
  }
}
