import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'card_page.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Asks how much somebody wants to add and what their card pays in, and then shows what that costs.
class AddMoneyPage extends StatefulWidget {
  const AddMoneyPage({required this.model, super.key});

  /// Can be opened once the [model] has the terms.
  static Future<void> open(BuildContext context, WalletModel model) =>
      Navigator.push(context, MaterialPageRoute<void>(builder: (_) => AddMoneyPage(model: model)));

  final WalletModel model;

  @override
  State<AddMoneyPage> createState() => _AddMoneyPageState();
}

class _AddMoneyPageState extends State<AddMoneyPage> {
  final _typed = TextEditingController();
  late var _terms = widget.model.terms!;
  late var _wallet = widget.model.wallet!;
  late String _currency = _terms.currencies.first;
  bool _asking = false;
  String? _wrongAmount;
  String? _wrong;

  @override
  void dispose() {
    _typed.dispose();
    super.dispose();
  }

  void _enter(int amount) => setState(() {
    _typed.text = '$amount';
    _wrongAmount = _wrong = null;
  });

  Future<void> _ask() async {
    final here = ModalRoute.of(context)!;
    if (_asking || !here.isCurrent) {
      return; // asked again, the gateway would forget the price that lies over this page already
    }
    final amount = Money.tryRead(_typed.text, like: _terms.leastAtOnce);
    final wrongAmount = sayAmountToAdd(amount, _terms, _wallet);
    setState(() {
      _wrongAmount = wrongAmount;
      _wrong = null;
      _asking = wrongAmount == null;
    });
    if (amount == null || wrongAmount != null) {
      return;
    }

    try {
      final offer = await widget.model.offerTopUp(amount, _currency);
      if (mounted && here.isCurrent) {
        setState(() => _asking = false);
        CardPage.open(context, widget.model, offer, below: here);
      }
    } on WalletProblem catch (problem) {
      if (problem is Refused && problem.settlesEarlierTries) {
        await widget.model.refresh(); // the gateway knows more than was read here
      }
      _sayWhyNot(amount, problem);
    }
  }

  void _sayWhyNot(Money amount, WalletProblem problem) {
    final (terms, wallet) = (widget.model.terms, widget.model.wallet);
    if (!mounted || terms == null || wallet == null) {
      return; // whoever was signed out is told so on the page at the start
    }
    if (wallet.person.hurdle != null) {
      leaveForTheWallet(context); // it says why
      return;
    }
    setState(() {
      _asking = false;
      _terms = terms;
      _wallet = wallet;
      _wrongAmount = sayAmountToAdd(amount, terms, wallet);
      _wrong = _wrongAmount == null ? sayProblem(problem) : null;
    });
  }

  @override
  Widget build(BuildContext context) {
    final nothingFits = sayWhyNothingFits(_terms, _wallet);
    return Frame(
      field: PageHead('Add money', nothingFits ?? 'With a card from your own country. You see what it costs before you agree to anything.'),
      page: FormBox(
        children: [
          if (nothingFits == null) ..._howMuch(context),
          TextButton(onPressed: () => leave(context), child: const Text('Back')),
        ],
      ),
    );
  }

  List<Widget> _howMuch(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return [
      TextField(
        controller: _typed,
        enabled: !_asking,
        autofocus: Frame.isWide(context),
        keyboardType: const TextInputType.numberWithOptions(decimal: true),
        textInputAction: TextInputAction.done,
        autofillHints: null, // nobody wants to be offered an amount from before
        inputFormatters: [LengthLimitingTextInputFormatter(20)],
        style: text.titleLarge?.copyWith(fontFeatures: evenDigits),
        decoration: InputDecoration(
          labelText: 'Amount',
          prefixText: _terms.leastAtOnce.asset == Money.rupee ? '₹ ' : '${_terms.leastAtOnce.asset} ',
          errorText: _wrongAmount,
          helperText: sayRange(_terms),
        ),
        onChanged: (_) => setState(() => _wrongAmount = null),
        onSubmitted: (_) => _ask(),
      ),
      const SizedBox(height: 12),
      Wrap(
        spacing: 10,
        runSpacing: 10,
        children: [
          for (final amount in const [2000, 5000, 10000])
            if (_terms.leastAtOnce.whole(amount) case final money when sayAmountToAdd(money, _terms, _wallet) == null)
              OutlinedButton(onPressed: _asking ? null : () => _enter(amount), child: Text(money.short)),
        ],
      ),
      const SizedBox(height: 28),
      Heading('What your card pays in', style: text.titleMedium),
      const SizedBox(height: 4),
      _currencies(text),
      const SizedBox(height: 20),
      if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
      FilledButton(
        onPressed: _asking ? null : _ask,
        child: Text(_asking ? 'Working it out…' : 'See what it costs', textAlign: TextAlign.center),
      ),
      const SizedBox(height: 8),
    ];
  }

  Widget _currencies(TextTheme text) => RadioGroup<String>(
    groupValue: _currency,
    onChanged: (currency) {
      if (currency != null && !_asking) {
        setState(() => _currency = currency);
      }
    },
    child: Column(
      children: [
        for (final currency in _terms.currencies)
          RadioListTile<String>(
            value: currency,
            enabled: !_asking,
            contentPadding: EdgeInsets.zero,
            title: Text(sayCurrency(currency), style: text.bodyLarge),
          ),
      ],
    ),
  );
}
