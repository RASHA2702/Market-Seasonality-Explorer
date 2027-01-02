import 'dart:async';

import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/card_details.dart';
import '../data/card_money.dart';
import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'card_flow.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Shows what it costs to add money, and asks for the card that pays it.
class CardPage extends StatefulWidget {
  const CardPage({required this.model, required this.offer, this.below, super.key});

  static void open(BuildContext context, WalletModel model, TopUp offer, {Route<dynamic>? below}) => unawaited(
    Navigator.push(
      context,
      MaterialPageRoute<void>(
        builder: (_) => CardPage(model: model, offer: offer, below: below),
      ),
    ),
  );

  final WalletModel model;
  final TopUp offer;

  /// The page that asked how much, if this one lies on it. Once a card has been asked to pay there is no way back to that, only to the wallet.
  final Route<dynamic>? below;

  @override
  State<CardPage> createState() => _CardPageState();
}

class _CardPageState extends State<CardPage> {
  late TopUp _offer = widget.offer;
  final _number = TextEditingController();
  final _expiry = TextEditingController();
  final _code = TextEditingController();

  /// Another price has another button: whoever presses Enter twice has not seen it yet.
  var _button = GlobalKey();
  bool _paying = false;

  /// What was sent and got no answer. The card may have paid, so nothing else can be entered here until that is known.
  CardDetails? _unsure;
  String? _wrongNumber;
  String? _wrongExpiry;
  String? _wrongCode;
  String? _wrong;
  String? _notice;

  bool get _canGoBack => widget.below?.isActive ?? false;

  @override
  void dispose() {
    _number.dispose();
    _expiry.dispose();
    _code.dispose();
    super.dispose();
  }

  void _fillIn(TestCard card) {
    setState(() {
      _number.text = writeCardNumber(card.number);
      _expiry.text = '12/${(_offer.heldUntil.year + 3) % 100}';
      _code.text = '123';
      _wrongNumber = _wrongExpiry = _wrongCode = _wrong = null;
    });
    // On a phone the cards to try are below the button, and it may be out of sight.
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (_button.currentContext case final button?) {
        unawaited(Scrollable.ensureVisible(button, alignment: 0.5, duration: Durations.medium2));
      }
    });
  }

  CardDetails? _read(List<TestCard> cards) {
    setState(() {
      _wrongNumber = sayCardNumber(_number.text, cards);
      _wrongExpiry = sayExpiry(_expiry.text);
      _wrongCode = saySecurityCode(_code.text);
    });
    final (number, expiry) = (readTestCard(_number.text, cards), readExpiry(_expiry.text));
    return number == null || expiry == null || _wrongCode != null
        ? null
        : CardDetails(number: number, month: expiry.month, year: expiry.year, securityCode: _code.text);
  }

  Future<void> _pay() async {
    if (_paying) {
      return;
    }
    final card = _unsure ?? _read(widget.model.terms?.testCards ?? const []);
    if (card == null) {
      return;
    }
    if (_canGoBack) {
      Navigator.removeRoute(context, widget.below!);
    }
    setState(() {
      _paying = true;
      _wrong = _notice = null;
    });

    CardDetails? unsure;
    TopUp? paid;
    TopUp? offer;
    WalletProblem? problem;
    try {
      paid = await widget.model.payByCard(_offer, card);
    } on NoAnswer {
      unsure = card;
    } on Refused catch (refused) {
      problem = refused;
      if (!refused.settlesEarlierTries) {
        unsure = _unsure;
      } else if (refused.isAboutTheOffer) {
        (offer, problem) = await _askAgain();
      } else {
        await widget.model.refresh(); // the gateway knows more than was read here
      }
    } on SessionOver {
      // The page at the start says so, and closes this one.
    }

    if (!mounted) {
      return; // the page behind shows what became of it
    }
    if (paid != null) {
      goOnWith(context, widget.model, paid);
      return;
    }
    if (widget.model.wallet?.person.hurdle != null) {
      leaveForTheWallet(context); // it says why
      return;
    }
    setState(() {
      _paying = false;
      _unsure = unsure;
      _wrong = problem == null ? null : sayProblem(problem);
      if (offer != null) {
        _notice = 'That price was held until ${sayTime(context, _offer.heldUntil)}. Here is the new one.';
        _offer = offer;
        _button = GlobalKey();
      }
    });
  }

  /// What it costs by now, or why nobody can say.
  Future<(TopUp?, WalletProblem?)> _askAgain() async {
    try {
      return (await widget.model.offerTopUp(_offer.amount, _offer.charged.asset), null);
    } on WalletProblem catch (problem) {
      return (null, problem);
    }
  }

  @override
  Widget build(BuildContext context) {
    final cards = widget.model.terms?.testCards ?? const <TestCard>[];
    return PopScope(
      onPopInvokedWithResult: (popped, _) {
        // Nobody is here any more to try again, so the page at the start has to show what became of it.
        if (popped && widget.model.behind) {
          unawaited(widget.model.refresh());
        }
      },
      child: Frame(
        field: _WhatTheCardPays(_offer),
        page: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            FormBox(
              children: [
                _WhatItIsFor(_offer, terms: widget.model.terms),
                const SizedBox(height: 28),
                ..._card(cards),
                if (_unsure != null) ...[
                  const Notice(
                    'No answer came, so it is not clear yet whether your card was charged. Try again: it cannot be charged twice.',
                  ),
                  const SizedBox(height: 16),
                ],
                if (_notice case final notice?) ...[Notice(notice), const SizedBox(height: 16)],
                if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
                FilledButton(
                  key: _button,
                  onPressed: _paying ? null : _pay,
                  child: Text(
                    _paying
                        ? 'Asking your bank…'
                        : _unsure == null
                        ? 'Pay ${_offer.charged}'
                        : 'Try again',
                    textAlign: TextAlign.center,
                  ),
                ),
                const SizedBox(height: 8),
                TextButton(
                  onPressed: _paying || _unsure != null || cards.isEmpty ? null : () => _fillIn(cards.first),
                  child: const Text('Fill in a test card', textAlign: TextAlign.center),
                ),
                TextButton(
                  onPressed: () => leave(context),
                  child: Text(_canGoBack ? 'Back' : 'Back to my wallet', textAlign: TextAlign.center),
                ),
              ],
            ),
            const SizedBox(height: 32),
            _CardsToTry(cards, onChoose: _paying || _unsure != null ? null : _fillIn),
          ],
        ),
      ),
    );
  }

  List<Widget> _card(List<TestCard> cards) {
    final expiry = _field(
      _expiry,
      label: 'Expiry date',
      helper: 'MM/YY',
      wrong: _wrongExpiry,
      format: const AsOnACard.expiry(),
      onChanged: () => _wrongExpiry = null,
    );
    final code = _field(
      _code,
      label: 'Security code',
      helper: '3 digits',
      wrong: _wrongCode,
      format: FilteringTextInputFormatter.digitsOnly,
      most: 4,
      onChanged: () => _wrongCode = null,
      isLast: true,
    );
    return [
      _field(
        _number,
        label: 'Card number',
        helper: 'From the cards to try. Real ones are not taken.',
        wrong: _wrongNumber,
        format: const AsOnACard.number(),
        onChanged: () => _wrongNumber = null,
        isFirst: true,
      ),
      const SizedBox(height: 20),
      LayoutBuilder(
        builder: (context, room) => room.maxWidth < MediaQuery.textScalerOf(context).scale(260)
            ? Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [expiry, const SizedBox(height: 20), code])
            : Row(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Expanded(child: expiry),
                  const SizedBox(width: 16),
                  Expanded(child: code),
                ],
              ),
      ),
      const SizedBox(height: 24),
    ];
  }

  Widget _field(
    TextEditingController typed, {
    required String label,
    required String helper,
    required String? wrong,
    required TextInputFormatter format,
    required VoidCallback onChanged,
    int? most,
    bool isFirst = false,
    bool isLast = false,
  }) => TextField(
    controller: typed,
    enabled: !_paying && _unsure == null,
    autofocus: isFirst && Frame.isWide(context),
    keyboardType: TextInputType.number,
    textInputAction: isLast ? TextInputAction.done : TextInputAction.next,
    autocorrect: false,
    enableSuggestions: false,
    // Not the empty list that is there otherwise: with that, a browser may still offer a real card that it knows.
    autofillHints: null,
    inputFormatters: [format, if (most != null) LengthLimitingTextInputFormatter(most)],
    style: Theme.of(context).textTheme.titleLarge?.copyWith(fontFeatures: evenDigits),
    decoration: InputDecoration(labelText: label, helperText: helper, errorText: wrong),
    onChanged: (_) => setState(onChanged),
    onSubmitted: isLast ? (_) => _pay() : null,
  );
}

/// What somebody agrees to: the amount that goes off their card.
class _WhatTheCardPays extends StatelessWidget {
  const _WhatTheCardPays(this.offer);

  final TopUp offer;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        // One thing for a screen reader, as with the balance.
        Semantics(
          header: true,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text('Your card pays', style: text.bodyLarge),
              const SizedBox(height: 4),
              FittedBox(
                fit: BoxFit.scaleDown,
                child: Text('${offer.charged}', maxLines: 1, style: text.displayLarge?.copyWith(fontFeatures: evenDigits)),
              ),
            ],
          ),
        ),
        const SizedBox(height: 4),
        Text('That is all we charge. This price holds until ${sayTime(context, offer.heldUntil)}.', style: text.bodyLarge),
      ],
    );
  }
}

/// What the card pays for, in rupees, and how those become the card's currency.
class _WhatItIsFor extends StatelessWidget {
  const _WhatItIsFor(this.offer, {required this.terms});

  final TopUp offer;
  final TopUpTerms? terms;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    String percent(String? percent) => percent == null ? '' : ' ($percent%)';
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        AmountRow('You get', '${offer.amount}', style: text.titleMedium),
        AmountRow('Our fee${percent(terms?.feePercent)}', '${offer.fee}'),
        AmountRow('Tax on the fee${percent(terms?.taxPercent)}', '${offer.tax}'),
        AmountRow('Together', '${offer.total}'),
        AmountRow('Exchange rate', '${offer.charged.asset} 1 = ${offer.rate}'),
      ],
    );
  }
}

/// For whoever tries the wallet out: which cards there are and what happens with each.
class _CardsToTry extends StatelessWidget {
  const _CardsToTry(this.cards, {required this.onChoose});

  final List<TestCard> cards;
  final ValueChanged<TestCard>? onChoose;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Heading('Cards to try', style: text.titleLarge),
        const SizedBox(height: 8),
        Text('Choose one to fill it in. Any date that has not passed will do, and any 3 digits.', style: text.bodyLarge),
        const SizedBox(height: 8),
        for (final card in cards)
          ListTile(
            contentPadding: EdgeInsets.zero,
            enabled: onChoose != null,
            onTap: () => onChoose!(card),
            title: Text(writeCardNumber(card.number), style: text.titleMedium?.copyWith(fontFeatures: evenDigits)),
            subtitle: Text(card.meaning, style: text.bodyLarge),
          ),
      ],
    );
  }
}
