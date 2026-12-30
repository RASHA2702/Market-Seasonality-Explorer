import 'dart:async';

import 'package:material_ui/material_ui.dart';

import '../data/card_money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'card_flow.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'words.dart';

/// Says what became of a payment by card when the money is not in the wallet, and what somebody can do then.
class CardEndPage extends StatefulWidget {
  const CardEndPage({required this.model, required this.topUp, super.key});

  final WalletModel model;
  final TopUp topUp;

  @override
  State<CardEndPage> createState() => _CardEndPageState();
}

class _CardEndPageState extends State<CardEndPage> {
  bool _asking = false;
  String? _notice;
  String? _wrong;

  /// Lets another card pay if this came to nothing. Otherwise looks how far it has got.
  Future<void> _goOn() async {
    if (_asking) {
      return;
    }
    setState(() {
      _asking = true;
      _notice = _wrong = null;
    });
    String? notice;
    String? wrong;
    if (widget.topUp.status.cameToNothing) {
      wrong = await useAnotherCard(context, widget.model, widget.topUp);
    } else {
      (notice, wrong) = await _lookAgain();
    }
    if (mounted) {
      setState(() {
        _asking = false;
        _notice = notice;
        _wrong = wrong;
      });
    }
  }

  /// Shows what has come of it since. What there is to say if nothing has, or if nobody knows.
  Future<(String? notice, String? wrong)> _lookAgain() async {
    try {
      final topUp = await widget.model.lookAgain(widget.topUp);
      if (topUp.status == widget.topUp.status) {
        return ('Nothing has changed yet.', null);
      }
      if (mounted) {
        goOnWith(context, widget.model, topUp);
      }
      return (null, null);
    } on WalletProblem catch (problem) {
      return (null, sayProblem(problem));
    }
  }

  @override
  Widget build(BuildContext context) {
    final topUp = widget.topUp;
    final said = sayTopUp(topUp, until: '');
    // With a frozen wallet, or a visa that has ended, no other card can add anything either.
    final canGoOn = !topUp.status.cameToNothing || widget.model.wallet?.person.hurdle == null;
    return PopScope(
      onPopInvokedWithResult: (popped, _) {
        if (popped && widget.model.behind) {
          unawaited(widget.model.refresh());
        }
      },
      child: Frame(
        field: PageHead(said.line, said.more),
        page: FormBox(
          children: [
            if (_notice case final notice?) ...[Notice(notice), const SizedBox(height: 16)],
            if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
            if (canGoOn) ...[
              FilledButton(
                onPressed: _asking ? null : _goOn,
                child: Text(
                  _asking
                      ? 'One moment…'
                      : topUp.status.cameToNothing
                      ? 'Try another card'
                      : 'Check again',
                  textAlign: TextAlign.center,
                ),
              ),
              const SizedBox(height: 8),
            ],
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
