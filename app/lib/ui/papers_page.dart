import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/test_people.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Asks for the numbers of a passport and of the visa in it, and has them checked.
class PapersPage extends StatefulWidget {
  const PapersPage({required this.model, super.key});

  static Future<void> open(BuildContext context, WalletModel model) =>
      Navigator.push(context, MaterialPageRoute<void>(builder: (_) => PapersPage(model: model)));

  final WalletModel model;

  @override
  State<PapersPage> createState() => _PapersPageState();
}

class _PapersPageState extends State<PapersPage> {
  final _passport = TextEditingController();
  final _visa = TextEditingController();
  bool _sending = false;
  String? _wrongPassport;
  String? _wrongVisa;
  String? _wrong;

  @override
  void dispose() {
    _passport.dispose();
    _visa.dispose();
    super.dispose();
  }

  void _makeUp() {
    final made = makeUpPapers();
    setState(() {
      _passport.text = made.passport;
      _visa.text = made.visa;
      _wrongPassport = _wrongVisa = _wrong = null;
    });
  }

  Future<void> _send() async {
    if (_sending) {
      return;
    }
    final (passport, visa) = (readTestPassport(_passport.text), readTestVisa(_visa.text));
    setState(() {
      _wrongPassport = sayPassport(_passport.text);
      _wrongVisa = sayVisa(_visa.text);
      _wrong = null;
      _sending = passport != null && visa != null;
    });
    if (passport == null || visa == null) {
      return;
    }

    String? wrong;
    try {
      await widget.model.sendPapers(passport: passport, visa: visa);
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (!mounted) {
      return;
    }

    // Without an answer the wallet itself says whether the papers arrived.
    final stillNeeded = widget.model.wallet?.person.hurdle?.needsPapers ?? false;
    setState(() {
      _sending = false;
      _wrong = wrong;
    });
    if (wrong == null || !stillNeeded) {
      leave(context);
    }
  }

  @override
  Widget build(BuildContext context) => Frame(
    field: const _Why(),
    page: Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        FormBox(
          children: [
            _number(_passport, label: 'Passport number', helper: 'Made up: TEST and 5 digits.', wrong: _wrongPassport, isLast: false),
            const SizedBox(height: 20),
            _number(_visa, label: 'Visa number', helper: 'Made up: VISA and 5 digits.', wrong: _wrongVisa, isLast: true),
            const SizedBox(height: 24),
            if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
            FilledButton(
              onPressed: _sending ? null : _send,
              child: Text(_sending ? 'Checking…' : 'Send both numbers', textAlign: TextAlign.center),
            ),
            const SizedBox(height: 8),
            TextButton(onPressed: _sending ? null : _makeUp, child: const Text('Make both up for me')),
            TextButton(onPressed: () => leave(context), child: const Text('Back')),
          ],
        ),
        const SizedBox(height: 32),
        const _WhatTheNumbersDo(),
      ],
    ),
  );

  Widget _number(
    TextEditingController typed, {
    required String label,
    required String helper,
    required String? wrong,
    required bool isLast,
  }) => TextField(
    controller: typed,
    enabled: !_sending,
    autofocus: !isLast && Frame.isWide(context),
    textCapitalization: TextCapitalization.characters,
    textInputAction: isLast ? TextInputAction.done : TextInputAction.next,
    autocorrect: false,
    enableSuggestions: false,
    inputFormatters: [LengthLimitingTextInputFormatter(30)],
    style: Theme.of(context).textTheme.titleLarge?.copyWith(fontFeatures: evenDigits),
    decoration: InputDecoration(labelText: label, helperText: helper, errorText: wrong),
    onChanged: (_) => setState(() => isLast ? _wrongVisa = null : _wrongPassport = null),
    onSubmitted: isLast ? (_) => _send() : null,
  );
}

class _Why extends StatelessWidget {
  const _Why();

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Heading('Your passport and visa', style: text.headlineMedium),
        const SizedBox(height: 12),
        Text(
          'We check both numbers now. When you arrive in India, show the papers to our staff, and money can go in and out.',
          style: text.bodyLarge,
        ),
      ],
    );
  }
}

/// For whoever tries the wallet out: which numbers lead where.
class _WhatTheNumbersDo extends StatelessWidget {
  const _WhatTheNumbersDo();

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Heading('Numbers to try', style: text.titleLarge),
        const SizedBox(height: 8),
        Text('The last digit of the passport says what the check finds:', style: text.bodyLarge),
        for (final (:ends, :found) in testPassports)
          MergeSemantics(
            child: Padding(
              padding: const EdgeInsets.only(top: 4),
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.baseline,
                textBaseline: TextBaseline.alphabetic,
                children: [
                  SizedBox(
                    width: MediaQuery.textScalerOf(context).scale(64),
                    child: Text(ends, style: text.titleMedium),
                  ),
                  Expanded(child: Text(found, style: text.bodyLarge)),
                ],
              ),
            ),
          ),
        const SizedBox(height: 16),
        Text(
          'The last two digits of the visa say for how many days it still runs. With 00 it ends today, and with 99 it ended yesterday.',
          style: text.bodyLarge,
        ),
      ],
    );
  }
}
