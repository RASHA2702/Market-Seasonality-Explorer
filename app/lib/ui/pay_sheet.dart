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

/// Asks how much test money to add, or which test shop to pay and how much, and does it. Says so at the foot of the page when it is done.
Future<void> showMoneySheet(BuildContext context, WalletModel model, {required bool paying}) async {
  final messages = ScaffoldMessenger.of(context);
  final sheet = MoneySheet(model: model, paying: paying);
  final small = MediaQuery.sizeOf(context).width < 720;
  final MoneyRequest? done;
  if (small) {
    done = await showModalBottomSheet<MoneyRequest>(context: context, isScrollControlled: true, useSafeArea: true, builder: (_) => sheet);
  } else {
    done = await showDialog<MoneyRequest>(
      context: context,
      builder: (_) => Dialog(child: SizedBox(width: 460, child: sheet)),
    );
  }
  if (done != null) {
    final said = done.shop == null ? 'Added ${done.amount}.' : 'Paid ${done.amount} to ${done.shop}.';
    messages
      ..hideCurrentSnackBar()
      ..showSnackBar(SnackBar(content: Text(said), width: small ? null : 460));
  }
}

class MoneySheet extends StatefulWidget {
  const MoneySheet({required this.model, required this.paying, super.key});

  final WalletModel model;

  /// Whether a shop is paid. Otherwise money is added.
  final bool paying;

  @override
  State<MoneySheet> createState() => _MoneySheetState();
}

class _MoneySheetState extends State<MoneySheet> {
  static const _sides = EdgeInsets.symmetric(horizontal: 20);

  final _typed = TextEditingController();
  TestShop _shop = testShops.first;
  String? _wrong;
  bool _sending = false;

  /// What was sent and got no answer. It may have been done, so nothing else can be asked for here until that is known.
  MoneyRequest? _unsure;

  Wallet? get _wallet => widget.model.wallet;

  @override
  void initState() {
    super.initState();
    if (widget.paying) {
      _typed.text = '${_shop.price}';
    }
  }

  @override
  void dispose() {
    _typed.dispose();
    super.dispose();
  }

  void _enter(int amount) => setState(() {
    _typed.text = '$amount';
    _wrong = null;
  });

  Future<void> _send() async {
    final wallet = _wallet;
    if (_sending || wallet == null) {
      return;
    }

    var request = _unsure;
    if (request == null) {
      final amount = Money.tryRead(_typed.text, like: wallet.balance);
      final wrong = sayAmount(amount, wallet, paying: widget.paying);
      if (amount == null || wrong != null) {
        setState(() => _wrong = wrong);
        return;
      }
      request = widget.paying ? MoneyRequest.pay(_shop.name, amount) : MoneyRequest.add(amount);
    }

    setState(() {
      _sending = true;
      _wrong = null;
    });
    MoneyRequest? done;
    MoneyRequest? unsure;
    String? wrong;
    try {
      await widget.model.move(request);
      done = request;
    } on Refused catch (refused) {
      if (refused.settlesEarlierTries) {
        await widget.model.refresh(); // the gateway knows of money that moved since the wallet was read
      } else {
        unsure = _unsure;
      }
      wrong = sayRefusal(refused, _wallet ?? wallet);
    } on NoAnswer {
      unsure = request;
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
      leave(context, done); // if no money can go in or out any more, the page behind says why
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
    final verb = widget.paying ? 'Pay' : 'Add';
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
              child: Heading(widget.paying ? 'Pay a test shop' : 'Add test money', style: text.titleLarge),
            ),
            const SizedBox(height: 12),
            if (widget.paying)
              _shops(context, enabled: open)
            else
              Padding(
                padding: _sides,
                child: _amounts(wallet, enabled: open),
              ),
            const SizedBox(height: 16),
            Padding(
              padding: _sides,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  TextField(
                    controller: _typed,
                    enabled: open,
                    autofocus: !widget.paying,
                    keyboardType: const TextInputType.numberWithOptions(decimal: true),
                    textInputAction: TextInputAction.done,
                    inputFormatters: [LengthLimitingTextInputFormatter(20)],
                    style: text.titleLarge?.copyWith(fontFeatures: evenDigits),
                    decoration: InputDecoration(
                      labelText: 'Amount',
                      prefixText: wallet.balance.asset == Money.rupee ? '₹ ' : '${wallet.balance.asset} ',
                      errorText: _wrong,
                      helperText: widget.paying ? 'You have ${wallet.balance}.' : sayRoom(wallet),
                    ),
                    onChanged: (_) => setState(() => _wrong = null),
                    onSubmitted: (_) => _send(),
                  ),
                  if (_unsure != null) ...[
                    const SizedBox(height: 16),
                    Semantics(
                      liveRegion: true,
                      child: Text(
                        'No answer came, so it is not clear yet whether this was done. Try again: it cannot be done twice.',
                        style: text.bodyLarge,
                      ),
                    ),
                  ],
                  const SizedBox(height: 20),
                  FilledButton(
                    onPressed: _sending ? null : _send,
                    child: Text(
                      _sending
                          ? (widget.paying ? 'Paying…' : 'Adding…')
                          : _unsure != null
                          ? 'Try again'
                          : amount == null || amount.isZero
                          ? verb
                          : '$verb $amount',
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

  Widget _amounts(Wallet wallet, {required bool enabled}) => Wrap(
    spacing: 10,
    runSpacing: 10,
    children: [
      for (final amount in const [500, 2000, 5000])
        OutlinedButton(onPressed: enabled ? () => _enter(amount) : null, child: Text(wallet.balance.whole(amount).short)),
    ],
  );

  /// The shops, in rows that reach from edge to edge.
  Widget _shops(BuildContext context, {required bool enabled}) {
    final text = Theme.of(context).textTheme;
    return RadioGroup<TestShop>(
      groupValue: _shop,
      onChanged: (shop) {
        if (enabled && shop != null) {
          _shop = shop;
          _enter(shop.price);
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
