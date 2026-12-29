import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'door_page.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Asks for the code that was mailed. Signs in with it; the page at the start then shows the wallet, and closes this one.
class CodePage extends StatefulWidget {
  const CodePage({required this.model, required this.sent, required this.isNew, required this.again, super.key});

  final WalletModel model;
  final CodeSent sent;

  /// Whether this is somebody who signs up.
  final bool isNew;

  /// Has another code sent.
  final Future<CodeSent> Function() again;

  @override
  State<CodePage> createState() => _CodePageState();
}

class _CodePageState extends State<CodePage> {
  late CodeSent _sent = widget.sent;
  final _code = TextEditingController();
  bool _entering = false;
  bool _askingAgain = false;
  bool _isAnother = false;
  String? _wrongCode;
  String? _wrong;

  bool get _busy => _entering || _askingAgain;

  @override
  void dispose() {
    _code.dispose();
    super.dispose();
  }

  Future<void> _enter() async {
    if (_busy) {
      return;
    }
    final wrongCode = sayCode(_code.text);
    setState(() {
      _wrongCode = wrongCode;
      _wrong = null;
      _entering = wrongCode == null;
    });
    if (wrongCode != null) {
      return;
    }

    String? wrong;
    try {
      await widget.model.enterCode(_sent, _code.text.replaceAll(' ', ''));
      return; // the page at the start closes this one
    } on NoAnswer {
      wrong = 'No answer came. Try again. If the code no longer works then, go back and sign in: it may have done its work already.';
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (mounted) {
      setState(() {
        _entering = false;
        _wrong = wrong;
      });
    }
  }

  Future<void> _sendAnother() async {
    setState(() {
      _askingAgain = true;
      _wrongCode = _wrong = null;
    });
    CodeSent? sent;
    String? wrong;
    try {
      sent = await widget.again();
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (mounted) {
      setState(() {
        _askingAgain = false;
        _wrong = wrong;
        if (sent != null) {
          _sent = sent;
          _isAnother = true;
          _code.clear();
        }
      });
    }
  }

  void _signInInstead() => Navigator.pushAndRemoveUntil(
    context,
    MaterialPageRoute<void>(
      builder: (_) => DoorPage(model: widget.model, door: Door.signIn, address: _sent.sentTo),
    ),
    (route) => route.isFirst,
  );

  @override
  Widget build(BuildContext context) => Frame(
    field: _WhereItWent(_sent, isAnother: _isAnother),
    page: FormBox(
      children: [
        if (_sent.testMail case final mail?) ...[_TestMail(subject: mail.subject, text: mail.text), const SizedBox(height: 24)],
        TextField(
          controller: _code,
          enabled: !_busy,
          autofocus: true,
          keyboardType: TextInputType.number,
          textInputAction: TextInputAction.done,
          autofillHints: const [AutofillHints.oneTimeCode],
          inputFormatters: [FilteringTextInputFormatter.allow(RegExp('[0-9 ]')), LengthLimitingTextInputFormatter(11)],
          style: Theme.of(context).textTheme.titleLarge?.copyWith(fontFeatures: evenDigits),
          decoration: InputDecoration(labelText: 'Code', errorText: _wrongCode),
          onChanged: (_) => setState(() => _wrongCode = null),
          onSubmitted: (_) => _enter(),
        ),
        const SizedBox(height: 20),
        if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
        FilledButton(
          onPressed: _busy ? null : _enter,
          child: Text(
            widget.isNew ? (_entering ? 'Opening…' : 'Open my wallet') : (_entering ? 'Signing in…' : 'Sign in'),
            textAlign: TextAlign.center,
          ),
        ),
        const SizedBox(height: 8),
        TextButton(onPressed: _busy ? null : _sendAnother, child: Text(_askingAgain ? 'Sending…' : 'Send another code')),
        if (widget.isNew) TextButton(onPressed: _busy ? null : _signInInstead, child: const Text('Sign in instead')),
        TextButton(onPressed: () => leave(context), child: const Text('Back')),
      ],
    ),
  );
}

class _WhereItWent extends StatelessWidget {
  const _WhereItWent(this.sent, {required this.isAnother});

  final CodeSent sent;
  final bool isAnother;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    final until = MaterialLocalizations.of(context).formatTimeOfDay(
      TimeOfDay.fromDateTime(sent.worksUntil.toLocal()),
      alwaysUse24HourFormat: MediaQuery.alwaysUse24HourFormatOf(context),
    );
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Heading('Enter the code', style: text.headlineMedium),
        const SizedBox(height: 12),
        Semantics(
          container: true,
          liveRegion: isAnother, // the first one is read with the page
          child: Text(
            'We sent ${isAnother ? 'another mail' : 'a mail'} to ${sent.sentTo}. The code in it works until $until.',
            style: text.bodyLarge,
          ),
        ),
      ],
    );
  }
}

/// What would have been mailed. The sandbox sends no mail, so it is shown here.
class _TestMail extends StatelessWidget {
  const _TestMail({required this.subject, required this.text});

  final String subject;
  final String text;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          'No mail is sent in this trial. This is what it would say:',
          style: theme.textTheme.bodyMedium?.copyWith(color: Look.of(context).muted),
        ),
        const SizedBox(height: 8),
        DecoratedBox(
          decoration: BoxDecoration(
            color: theme.colorScheme.surfaceContainerLow,
            border: Border.all(color: theme.colorScheme.outlineVariant),
            borderRadius: const BorderRadius.all(Radius.circular(8)),
          ),
          child: Padding(
            padding: const EdgeInsets.fromLTRB(16, 12, 16, 14),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Text(subject, style: theme.textTheme.titleMedium),
                const SizedBox(height: 4),
                Text(text, style: theme.textTheme.bodyMedium),
              ],
            ),
          ),
        ),
      ],
    );
  }
}
