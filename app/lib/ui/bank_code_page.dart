import 'dart:async';

import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/card_money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'card_flow.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Asks for the code without which the bank does not let a card pay.
class BankCodePage extends StatefulWidget {
  const BankCodePage({required this.model, required this.topUp, super.key});

  static Future<void> open(BuildContext context, WalletModel model, TopUp topUp) => Navigator.push(
    context,
    MaterialPageRoute<void>(
      builder: (_) => BankCodePage(model: model, topUp: topUp),
    ),
  );

  final WalletModel model;
  final TopUp topUp;

  @override
  State<BankCodePage> createState() => _BankCodePageState();
}

class _BankCodePageState extends State<BankCodePage> {
  late TopUp _topUp = widget.topUp;
  final _code = TextEditingController();
  bool _confirming = false;
  bool _askingAnew = false;

  /// Whether a code was sent and no answer came. If it was the right one, this card has paid.
  bool _unsure = false;
  String? _wrongCode;
  String? _wrong;

  bool get _busy => _confirming || _askingAnew;

  @override
  void dispose() {
    _code.dispose();
    super.dispose();
  }

  Future<void> _confirm() async {
    if (_busy) {
      return;
    }
    final wrongCode = sayBankCode(_code.text);
    setState(() {
      _wrongCode = wrongCode;
      _wrong = null;
      _confirming = wrongCode == null;
    });
    if (wrongCode != null) {
      return;
    }

    TopUp? topUp;
    String? wrong;
    try {
      topUp = await widget.model.enterBankCode(_topUp, _code.text.trim());
    } on NoAnswer {
      wrong = 'No answer came, so it is not clear yet whether your card was charged. Try again: it cannot be charged twice.';
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (!mounted) {
      return;
    }
    if (topUp != null && topUp.status != TopUpStatus.awaitingCode) {
      goOnWith(context, widget.model, topUp);
      return;
    }
    setState(() {
      _confirming = false;
      _unsure = topUp == null;
      _wrong = wrong;
      if (topUp != null) {
        _topUp = topUp;
        _code.clear();
        _wrongCode = 'That was not the code. You can try ${topUp.triesLeft == 1 ? 'once' : '${topUp.triesLeft} times'} more.';
      }
    });
  }

  /// Another card pays the same. The bank of this one is no longer waited for as soon as that card is asked.
  Future<void> _useAnother() async {
    if (_busy) {
      return;
    }
    setState(() {
      _askingAnew = true;
      _wrongCode = _wrong = null;
    });
    String? wrong;
    if (_unsure) {
      wrong = await _findOut();
    }
    if (mounted && !_unsure) {
      wrong = await useAnotherCard(context, widget.model, _topUp);
    }
    if (mounted) {
      setState(() {
        _askingAnew = false;
        _wrong = wrong;
      });
    }
  }

  /// Finds out whether this card has paid, so that no other one pays the same as well. If it has, or something else came of it, that is shown.
  /// Says why if nobody knows.
  Future<String?> _findOut() async {
    try {
      final topUp = await widget.model.lookAgain(_topUp);
      if (topUp.status == TopUpStatus.awaitingCode) {
        _unsure = false;
      } else if (mounted) {
        goOnWith(context, widget.model, topUp);
      }
      return null;
    } on WalletProblem catch (problem) {
      return sayProblem(problem);
    }
  }

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    final said = sayTopUp(_topUp, until: sayTime(context, _topUp.answerBy!));
    return PopScope(
      onPopInvokedWithResult: (popped, _) {
        if (!popped) {
          return;
        }
        forgetWhatWasTyped();
        if (widget.model.behind) {
          unawaited(widget.model.refresh());
        }
      },
      child: Frame(
        field: PageHead(said.line, said.more),
        page: FormBox(
          children: [
            if (widget.model.terms?.testBankCode case final code?) ...[
              Text('No bank sends anything in this trial. The code is $code.', style: text.bodyLarge),
              const SizedBox(height: 20),
            ],
            TextField(
              controller: _code,
              enabled: !_busy,
              autofocus: true,
              keyboardType: TextInputType.number,
              textInputAction: TextInputAction.done,
              autofillHints: const [AutofillHints.oneTimeCode],
              inputFormatters: [LengthLimitingTextInputFormatter(20)],
              style: text.titleLarge?.copyWith(fontFeatures: evenDigits),
              decoration: InputDecoration(labelText: 'Code from your bank', errorText: _wrongCode),
              onChanged: (_) => setState(() => _wrongCode = null),
              onSubmitted: (_) => _confirm(),
            ),
            const SizedBox(height: 20),
            if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
            FilledButton(
              onPressed: _busy ? null : _confirm,
              child: Text(_confirming ? 'Asking your bank…' : 'Confirm', textAlign: TextAlign.center),
            ),
            const SizedBox(height: 8),
            TextButton(
              onPressed: _busy ? null : _useAnother,
              child: Text(_askingAnew ? 'One moment…' : 'Use another card', textAlign: TextAlign.center),
            ),
            TextButton(
              onPressed: () => leave(context),
              child: const Text('Back to my wallet', textAlign: TextAlign.center),
            ),
          ],
        ),
      ),
    );
  }
}
