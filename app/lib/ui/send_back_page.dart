import 'dart:async';

import 'package:material_ui/material_ui.dart';

import '../data/card_money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Shows what each card gets when all that is left goes back to the cards it came from, and sends it.
class SendBackPage extends StatefulWidget {
  const SendBackPage({required this.model, super.key});

  static Future<void> open(BuildContext context, WalletModel model) =>
      Navigator.push(context, MaterialPageRoute<void>(builder: (_) => SendBackPage(model: model)));

  final WalletModel model;

  @override
  State<SendBackPage> createState() => _SendBackPageState();
}

class _SendBackPageState extends State<SendBackPage> {
  /// What the cards get. Null until that is known, and when nobody can say it.
  SendBack? _offer;
  bool _asking = true;
  bool _sending = false;

  /// Whether it was agreed to and no answer came. It may have been done, so this has to be known before anything else is asked for.
  bool _unsure = false;
  String? _notice;
  WalletProblem? _problem;

  @override
  void initState() {
    super.initState();
    unawaited(_ask());
  }

  Future<void> _ask({String? notice}) async {
    SendBack? offer;
    WalletProblem? problem;
    try {
      offer = await widget.model.offerSendBack();
    } on WalletProblem catch (found) {
      problem = found;
      if (found is Refused && found.settlesEarlierTries) {
        await widget.model.refresh(); // the gateway knows more than was read here
      }
    }
    if (mounted) {
      setState(() {
        _asking = _sending = _unsure = false;
        _offer = offer;
        _notice = offer == null ? null : notice;
        _problem = problem;
      });
    }
  }

  void _askAgain() {
    if (_asking) {
      return;
    }
    setState(() {
      _asking = true;
      _problem = null;
    });
    unawaited(_ask());
  }

  Future<void> _send(SendBack offer) async {
    if (_sending) {
      return;
    }
    setState(() {
      _sending = true;
      _notice = _problem = null;
    });
    var unsure = _unsure;
    WalletProblem? problem;
    try {
      final sent = await widget.model.sendBack(offer);
      if (mounted && (ModalRoute.isCurrentOf(context) ?? false)) {
        sayDone(ScaffoldMessenger.of(context), sent.isDone ? 'Sent ${sent.total} back.' : '${sent.total} is on its way back.');
        leave(context);
      }
      return;
    } on NoAnswer {
      unsure = true;
    } on Refused catch (refused) {
      if (refused.settlesEarlierTries) {
        // It was offered too long ago, or somebody used this wallet elsewhere. What was read here is out of date as well.
        await widget.model.refresh();
        await _ask(notice: 'That could not be sent any more. This is what your cards get now.');
        return;
      }
      problem = refused;
    } on SessionOver {
      return; // the page at the start says so, and closes this one
    }
    if (mounted) {
      setState(() {
        _sending = false;
        _unsure = unsure;
        _problem = problem;
      });
    }
  }

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    final offer = _offer;
    return PopScope(
      onPopInvokedWithResult: (popped, _) {
        // Nobody is here any more to try again, so the page at the start has to show what became of it.
        if (popped && widget.model.behind) {
          unawaited(widget.model.refresh());
        }
      },
      child: Frame(
        field: const PageHead(
          'Send back what is left',
          'It goes to the cards it came from, at today’s rate. Sending it is free. The fee for adding it is not paid back.',
        ),
        page: FormBox(
          children: [
            if (_asking) ...[Text('Working out what your cards get…', style: text.bodyLarge), const SizedBox(height: 16)],
            if (offer != null) ..._whatGoesBack(context, offer),
            if (_unsure) ...[
              const Notice('No answer came, so it is not clear yet whether this was sent. Try again: it cannot be sent twice.'),
              const SizedBox(height: 16),
            ],
            if (_notice case final notice?) ...[Notice(notice), const SizedBox(height: 16)],
            if (_problem case final problem?) ...[Wrong(sayProblem(problem)), const SizedBox(height: 16)],
            if (offer != null)
              FilledButton(
                key: ValueKey(offer.id), // another offer has another button: whoever presses Enter twice has not seen it yet
                onPressed: _sending ? null : () => _send(offer),
                child: Text(
                  _sending
                      ? 'Sending…'
                      : _unsure
                      ? 'Try again'
                      : 'Send ${offer.total} back',
                  textAlign: TextAlign.center,
                ),
              )
            else if (_problem?.mayPass ?? false)
              FilledButton(
                onPressed: _askAgain,
                child: const Text('Try again', textAlign: TextAlign.center),
              ),
            const SizedBox(height: 8),
            TextButton(onPressed: () => leave(context), child: const Text('Back')),
          ],
        ),
      ),
    );
  }

  List<Widget> _whatGoesBack(BuildContext context, SendBack offer) {
    final text = Theme.of(context).textTheme;
    final aside = text.bodyMedium?.copyWith(color: Look.of(context).muted);
    return [
      for (final part in offer.parts) ...[
        AmountRow('${sayCard(part.card)} gets', '${part.returned}', style: text.titleMedium),
        Text('for ${part.amount}, at ${part.returned.asset} 1 = ${part.rate}', style: aside),
        const SizedBox(height: 12),
      ],
      if (offer.stays case final stays? when !stays.isZero) ...[
        Text('$stays stays in your wallet, because no card gets back more than it paid.', style: text.bodyLarge),
        const SizedBox(height: 12),
      ],
      Text('This holds until ${sayTime(context, offer.heldUntil)}.', style: aside),
      const SizedBox(height: 20),
    ];
  }
}
