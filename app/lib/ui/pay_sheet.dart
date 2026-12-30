import 'dart:async';

import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/money.dart';
import '../data/test_shops.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'form_parts.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Asks which test shop to pay and how much, and pays it. Says so at the foot of the page when it is done.
Future<void> showPaySheet(BuildContext context, WalletModel model) async {
  final messages = ScaffoldMessenger.of(context);
  final sheet = PaySheet(model: model);
  final Payment? done;
  if (MediaQuery.sizeOf(context).width < 720) {
    done = await showModalBottomSheet<Payment>(context: context, isScrollControlled: true, useSafeArea: true, builder: (_) => sheet);
  } else {
    done = await showDialog<Payment>(
      context: context,
      builder: (_) => Dialog(child: SizedBox(width: 460, child: sheet)),
    );
  }
  if (done != null) {
    sayDone(messages, 'Paid ${done.amount} to ${done.shop}.');
  }
}

class PaySheet extends StatefulWidget {
  const PaySheet({required this.model, super.key});

  final WalletModel model;

  @override
  State<PaySheet> createState() => _PaySheetState();
}

class _PaySheetState extends State<PaySheet> {
  static const _sides = EdgeInsets.symmetric(horizontal: 20);

  TestShop _shop = testShops.first;
  late final _typed = TextEditingController(text: '${_shop.price}');
  String? _wrong;
  bool _sending = false;

  /// What was sent and got no answer. It may have been done, so nothing else can be asked for here until that is known.
  Payment? _unsure;

  Wallet? get _wallet => widget.model.wallet;

  @override
  void dispose() {
    _typed.dispose();
    super.dispose();
  }

  void _choose(TestShop shop) => setState(() {
    _shop = shop;
    _typed.text = '${shop.price}';
    _wrong = null;
  });

  Future<void> _send() async {
    final wallet = _wallet;
    if (_sending || wallet == null) {
      return;
    }

    var payment = _unsure;
    if (payment == null) {
      final amount = Money.tryRead(_typed.text, like: wallet.balance);
      final wrong = sayAmount(amount, wallet);
      if (amount == null || wrong != null) {
        setState(() => _wrong = wrong);
        return;
      }
      payment = Payment(_shop.name, amount);
    }

    setState(() {
      _sending = true;
      _wrong = null;
    });
    Payment? done;
    Payment? unsure;
    String? wrong;
    try {
      await widget.model.pay(payment);
      done = payment;
    } on Refused catch (refused) {
      if (refused.settlesEarlierTries) {
        await widget.model.refresh(); // the gateway knows of money that moved since the wallet was read
      } else {
        unsure = _unsure;
      }
      wrong = sayRefusal(refused, _wallet ?? wallet);
    } on NoAnswer {
      unsure = payment;
    } on SessionOver {
      // The page behind says so, and closes this.
    }

    if (!mounted) {
      return; // the page behind shows what became of it
    }
    setState(() {
      _sending = false;
      _unsure = unsure;
      _wrong = wrong;
    });
    if (done != null || _wallet?.person.hurdle != null) {
      leave(context, done); // if nobody can be paid any more, the page behind says why
    }
  }

  @override
  Widget build(BuildContext context) {
    final wallet = _wallet;
    if (wallet == null) {
      return const SizedBox.shrink();
    }

    final text = Theme.of(context).textTheme;
    final open = !_sending && _unsure == null;
    final amount = Money.tryRead(_typed.text, like: wallet.balance);
    return PopScope(
      onPopInvokedWithResult: (popped, result) {
        // Nobody is here any more to try again, so the page has to show what became of it.
        if (popped && widget.model.behind) {
          unawaited(widget.model.refresh());
        }
      },
      child: SingleChildScrollView(
        padding: const EdgeInsets.symmetric(vertical: 24) + EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(context).bottom),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          mainAxisSize: MainAxisSize.min,
          children: [
            Padding(
              padding: _sides,
              child: Heading('Pay a test shop', style: text.titleLarge),
            ),
            const SizedBox(height: 12),
            _shops(context, enabled: open),
            const SizedBox(height: 16),
            Padding(
              padding: _sides,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  TextField(
                    controller: _typed,
                    enabled: open,
                    keyboardType: const TextInputType.numberWithOptions(decimal: true),
                    textInputAction: TextInputAction.done,
                    autofillHints: null, // nobody wants to be offered an amount from before
                    inputFormatters: [LengthLimitingTextInputFormatter(20)],
                    style: text.titleLarge?.copyWith(fontFeatures: evenDigits),
                    decoration: InputDecoration(
                      labelText: 'Amount',
                      prefixText: wallet.balance.asset == Money.rupee ? '₹ ' : '${wallet.balance.asset} ',
                      errorText: _wrong,
                      helperText: 'You have ${wallet.balance}.',
                    ),
                    onChanged: (_) => setState(() => _wrong = null),
                    onSubmitted: (_) => _send(),
                  ),
                  if (_unsure != null) ...[
                    const SizedBox(height: 16),
                    const Notice('No answer came, so it is not clear yet whether this was done. Try again: it cannot be done twice.'),
                  ],
                  const SizedBox(height: 20),
                  FilledButton(
                    onPressed: _sending ? null : _send,
                    child: Text(
                      _sending
                          ? 'Paying…'
                          : _unsure != null
                          ? 'Try again'
                          : amount == null || amount.isZero
                          ? 'Pay'
                          : 'Pay $amount',
                      textAlign: TextAlign.center,
                    ),
                  ),
                  const SizedBox(height: 8),
                  TextButton(onPressed: () => leave(context), child: const Text('Close')),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }

  /// The shops, in rows that reach from edge to edge.
  Widget _shops(BuildContext context, {required bool enabled}) {
    final text = Theme.of(context).textTheme;
    return RadioGroup<TestShop>(
      groupValue: _shop,
      onChanged: (shop) {
        if (enabled && shop != null) {
          _choose(shop);
        }
      },
      child: Column(
        children: [
          for (final shop in testShops)
            RadioListTile<TestShop>(
              value: shop,
              enabled: enabled,
              contentPadding: const EdgeInsetsDirectional.only(start: 12, end: 20),
              title: Text(shop.name, style: text.bodyLarge),
              secondary: Text(
                _wallet!.balance.whole(shop.price).short,
                style: text.bodyLarge?.copyWith(color: Look.of(context).muted, fontFeatures: evenDigits),
              ),
            ),
        ],
      ),
    );
  }
}
