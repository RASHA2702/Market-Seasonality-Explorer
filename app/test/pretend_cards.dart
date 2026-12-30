import 'package:http/http.dart' as http;
import 'package:wallet_app/data/money.dart';

import 'pretend_gateway.dart';

/// The cards of the sandbox that the tests use, by what happens with them.
const british = '4000008260000000';
const american = '4000008400000001';
const german = '4000002760003184';
const poor = '4000008260003178';
const indian = '4111111111111111';

/// The part of the pretend gateway for money between a wallet and somebody's cards. Its amounts and its words are those of the real one.
class PretendCards {
  PretendCards(this._gateway);

  static const bankCode = '123456';
  static const _paise = 100;
  static const _least = 500 * _paise;
  static const _offerHolds = Duration(minutes: 10);
  static const _bankWaits = Duration(minutes: 5);

  static const _cards = {
    british: 'From the United Kingdom: approved at once',
    american: 'From the United States: approved at once',
    '4000000360000006': 'From Australia: approved at once',
    german: 'From Germany: the bank asks for a code, then approves',
    poor: 'From the United Kingdom: the bank asks for a code, then finds too little money',
    indian: "From India: not accepted, because a visitor's wallet takes money from abroad only",
  };

  /// What one unit is worth when it comes in, and what it costs when it goes back, in hundredths of a paisa.
  final Map<String, ({int inward, int back})> rates = {
    'USD': (inward: 838983, back: 855933),
    'GBP': (inward: 1065508, back: 1087034),
    'EUR': (inward: 906102, back: 924407),
    'AUD': (inward: 553729, back: 564915),
    'CAD': (inward: 604067, back: 616271),
  };

  final PretendGateway _gateway;
  int _ids = 0;

  /// The most that somebody can add in a month.
  Money mostInAMonth = const Money(Money.rupee, 200000 * _paise);

  /// Whether what a card pays, or gets back, takes a while. Until [arrive] it is on its way.
  bool slow = false;

  /// Answers a request that has to do with cards. Null if this one has not.
  http.Response? answer(http.Request request, KeptWallet kept, Map<String, Object?> sent) {
    final path = request.url.path;
    if (!path.startsWith('/v1/wallet/top-ups') && !path.startsWith('/v1/wallet/send-backs')) {
      return null;
    }
    final parts = path.split('/').skip(3).toList(); // top-ups, its id, and what to do with it
    return switch ((request.method, parts)) {
      ('GET', ['top-ups', 'terms']) => PretendGateway.json(_terms(kept)),
      ('POST', ['top-ups']) => _offer(kept, sent),
      ('GET', ['top-ups', final id]) => _found(kept, id, _told),
      ('POST', ['top-ups', final id, 'card']) => _found(kept, id, (topUp) => _pay(kept, topUp, sent)),
      ('POST', ['top-ups', final id, 'code']) => _found(kept, id, (topUp) => _enterCode(kept, topUp, sent['code']! as String)),
      ('POST', ['send-backs']) => _offerBack(kept),
      ('POST', ['send-backs', final id, 'confirm']) => _confirm(kept, id),
      _ => http.Response('', 404),
    };
  }

  /// What was on its way is there now.
  void arrive(KeptWallet kept) {
    for (final topUp in kept.topUps) {
      if (topUp.status == 'UnderWay') {
        _putIn(kept, topUp);
      } else if (topUp.status == 'Returning') {
        topUp.status = 'Returned';
      }
    }
    for (final part in kept.sentBack) {
      part['status'] = 'Returned';
    }
  }

  /// What somebody has to be told with their wallet.
  Map<String, Object?> news(KeptWallet kept) {
    final latest = kept.topUps.where((topUp) => topUp.status != 'Offered').lastOrNull;
    return {
      'topUps': [
        for (final topUp in kept.topUps.reversed)
          if (const {'UnderWay', 'AwaitingCode', 'Returning'}.contains(topUp.status) ||
              (topUp == latest && const {'NotTaken', 'Returned'}.contains(topUp.status)))
            _json(topUp),
      ],
      'sendBacks': [
        for (final part in kept.sentBack)
          if (part['status'] == 'Returning') part,
      ],
    };
  }

  Map<String, Object?> _terms(KeptWallet kept) => {
    'currencies': [...rates.keys],
    'leastAtOnce': _rupees(_least),
    'mostNow': _rupees(_mostNow(kept)),
    'mostInAMonth': _rupees(mostInAMonth.units),
    'addedThisMonth': _rupees(_added(kept)),
    'feePercent': '2.00',
    'taxPercent': '18.00',
    'test': {
      'cards': [
        for (final MapEntry(key: number, value: meaning) in _cards.entries) {'number': number, 'meaning': meaning},
      ],
      'bankCode': bankCode,
    },
  };

  static int _added(KeptWallet kept) => [
    0,
    for (final topUp in kept.topUps)
      if (topUp.status == 'Added') topUp.amount,
  ].reduce((sum, amount) => sum + amount);

  int _mostNow(KeptWallet kept) {
    final (room, left) = (_gateway.most.units - kept.balance.units, mostInAMonth.units - _added(kept));
    final most = room < left ? room : left;
    return most < 0 ? 0 : most;
  }

  /// Why this cannot be added now; null if it can.
  String? _whyNot(KeptWallet kept, int amount) =>
      kept.whyMoneyStands ??
      (kept.balance.units + amount > _gateway.most.units
          ? 'WALLET_FULL'
          : _added(kept) + amount > mostInAMonth.units
          ? 'MONTHLY_LIMIT'
          : null);

  http.Response _offer(KeptWallet kept, Map<String, Object?> sent) {
    final amount = Money.fromGateway(Money.rupee, sent['amount']! as String).units;
    final currency = sent['currency']! as String;
    if (amount < _least) {
      return PretendGateway.refusal('AMOUNT_TOO_SMALL');
    }
    if (_whyNot(kept, amount) case final refusal?) {
      return PretendGateway.refusal(refusal);
    }
    final fee = (amount / 50).round();
    final tax = (fee * 18 / 100).round();
    final topUp = KeptTopUp(
      id: '7d3c1f4e-0000-4000-a000-${'${++_ids}'.padLeft(12, '0')}',
      amount: amount,
      fee: fee,
      tax: tax,
      currency: currency,
      rate: rates[currency]!.inward,
      charged: ((amount + fee + tax) * 10000 / rates[currency]!.inward).ceil(),
      heldUntil: _gateway.now.add(_offerHolds),
    );
    kept.topUps
      ..removeWhere((other) => other.status == 'Offered') // only the last offer holds
      ..add(topUp);
    return PretendGateway.json(_json(topUp), 201);
  }

  http.Response _found(KeptWallet kept, String id, http.Response Function(KeptTopUp topUp) answer) {
    final topUp = kept.topUps.where((topUp) => topUp.id == id).firstOrNull;
    return topUp == null ? PretendGateway.refusal('NOT_FOUND', 404) : answer(topUp);
  }

  http.Response _pay(KeptWallet kept, KeptTopUp topUp, Map<String, Object?> sent) {
    if (topUp.status != 'Offered') {
      return _told(topUp);
    }
    final number = sent['number']! as String;
    final (month, year) = (sent['expiryMonth']! as int, sent['expiryYear']! as int);
    final earlier = kept.topUps.where((other) => const {'UnderWay', 'AwaitingCode'}.contains(other.status)).firstOrNull;
    final refusal = !_cards.containsKey(number)
        ? 'TEST_CARDS_ONLY'
        : !DateTime(year, month + 1).isAfter(_gateway.now)
        ? 'INVALID_EXPIRY'
        : (sent['securityCode']! as String).length != 3
        ? 'INVALID_SECURITY_CODE'
        : number == indian
        ? 'CARD_COUNTRY_NOT_ACCEPTED'
        : !_gateway.now.isBefore(topUp.heldUntil)
        ? 'OFFER_OVER'
        : earlier?.status == 'UnderWay'
        ? 'TOP_UP_IN_PROGRESS'
        : _whyNot(kept, topUp.amount);
    if (refusal != null) {
      return PretendGateway.refusal(refusal);
    }

    if (earlier != null) {
      earlier.end('SUPERSEDED', 'You used another card instead. Nothing was taken from your card.');
    }
    topUp
      ..number = number
      ..answerBy = _gateway.now.add(_bankWaits);
    if (number == german || number == poor) {
      topUp
        ..status = 'AwaitingCode'
        ..triesLeft = 3;
    } else {
      _agree(kept, topUp);
    }
    return _told(topUp);
  }

  http.Response _enterCode(KeptWallet kept, KeptTopUp topUp, String code) {
    if (topUp.status != 'AwaitingCode') {
      return _told(topUp);
    }
    if (!_gateway.now.isBefore(topUp.answerBy!)) {
      topUp.end(
        'TIMED_OUT',
        'Your bank did not agree in time. Nothing was taken from your card. If your bank shows it as pending, that goes away by itself after '
            'some days.',
      );
    } else if (code != bankCode) {
      topUp.triesLeft = topUp.triesLeft! - 1;
      if (topUp.triesLeft == 0) {
        topUp.end('AUTHENTICATION_FAILED', 'The code from your bank was wrong too often. Nothing was taken from your card.');
      }
    } else if (topUp.number == poor) {
      topUp.end('INSUFFICIENT_FUNDS', 'There is not enough money on this card. Nothing was taken from your card.');
    } else {
      _agree(kept, topUp);
    }
    return _told(topUp);
  }

  /// The bank agrees, and the money moves.
  void _agree(KeptWallet kept, KeptTopUp topUp) {
    topUp.status = 'UnderWay';
    if (!slow) {
      _putIn(kept, topUp);
    }
  }

  void _putIn(KeptWallet kept, KeptTopUp topUp) {
    if (kept.whyMoneyStands != null) {
      topUp
        ..status = 'Returned'
        ..reason = (
          code: kept.whyMoneyStands!,
          message:
              'Your wallet was frozen in the meantime. All of the money went back to your card. Your bank may take some days to show it.',
        );
      return;
    }
    topUp.status = 'Added';
    kept.move(topUp.amount, topUp.label, _gateway.now);
  }

  http.Response _told(KeptTopUp topUp) => PretendGateway.json(_json(topUp));

  http.Response _offerBack(KeptWallet kept) {
    if (kept.whyNothingGoesBack case final refusal?) {
      return PretendGateway.refusal(refusal);
    }
    var left = kept.balance.units;
    final parts = <Map<String, Object?>>[];
    for (final topUp in kept.topUps.reversed) {
      final can = topUp.status == 'Added' ? topUp.amount - topUp.gotBack : 0;
      final amount = can < left ? can : left;
      if (amount > 0) {
        final rate = rates[topUp.currency]!.back;
        parts.add({
          'card': topUp.label,
          'amount': _rupees(amount),
          'rate': _rate(rate),
          'returned': _amount(topUp.currency, (amount * 10000 / rate).floor()),
          'status': 'Offered',
          'topUp': topUp.id, // the real one says nothing of the kind, and the app has no use for it
        });
        left -= amount;
      }
    }
    if (parts.isEmpty) {
      return PretendGateway.refusal('NOTHING_TO_SEND_BACK');
    }
    final offer = kept.offeredBack = (
      id: '7d3c1f4e-0000-4000-b000-${'${++_ids}'.padLeft(12, '0')}',
      total: kept.balance.units - left,
      heldUntil: _gateway.now.add(_offerHolds),
      parts: parts,
    );
    return PretendGateway.json(_backJson(offer, stays: left), 201);
  }

  http.Response _confirm(KeptWallet kept, String id) {
    final offer = kept.offeredBack;
    if (offer == null || offer.id != id) {
      return PretendGateway.refusal('NOT_FOUND', 404);
    }
    if (offer.parts.first['status'] != 'Offered') {
      return PretendGateway.json(_backJson(offer));
    }
    final refusal =
        kept.whyNothingGoesBack ??
        (offer.total > kept.balance.units
            ? 'NOT_ENOUGH_MONEY'
            : !_gateway.now.isBefore(offer.heldUntil)
            ? 'OFFER_OVER'
            : null);
    if (refusal != null) {
      return PretendGateway.refusal(refusal);
    }
    for (final part in offer.parts) {
      final units = Money.read(part['amount']).units;
      part['status'] = slow ? 'Returning' : 'Returned';
      kept
        ..move(-units, part['card']! as String, _gateway.now, kind: 'SentBack')
        ..sentBack.add(part)
        ..topUps.firstWhere((topUp) => topUp.id == part['topUp']).gotBack += units;
    }
    return PretendGateway.json(_backJson(offer));
  }

  static Map<String, Object?> _json(KeptTopUp topUp) => {
    'topUpId': topUp.id,
    'status': topUp.status,
    'amount': _rupees(topUp.amount),
    'fee': _rupees(topUp.fee),
    'tax': _rupees(topUp.tax),
    'total': _rupees(topUp.amount + topUp.fee + topUp.tax),
    'rate': _rate(topUp.rate),
    'charged': _amount(topUp.currency, topUp.charged),
    'heldUntil': topUp.heldUntil.toUtc().toIso8601String(),
    'card': topUp.number == null
        ? null
        : {'label': topUp.label, 'answerBy': topUp.answerBy!.toUtc().toIso8601String(), 'triesLeft': topUp.triesLeft},
    'reason': topUp.reason == null ? null : {'code': topUp.reason!.code, 'message': topUp.reason!.message},
  };

  static Map<String, Object?> _backJson(KeptOfferBack offer, {int? stays}) {
    final states = {for (final part in offer.parts) part['status']};
    return {
      'offerId': offer.id,
      'status': states.length == 1 ? states.single : 'Returning',
      'total': _rupees(offer.total),
      'stays': stays == null ? null : _rupees(stays),
      'heldUntil': offer.heldUntil.toUtc().toIso8601String(),
      'parts': offer.parts,
    };
  }

  static String _rate(int hundredthsOfAPaisa) => Money(Money.rupee, hundredthsOfAPaisa, decimals: 4).toGateway();

  static Map<String, Object?> _rupees(int paise) => _amount(Money.rupee, paise);

  static Map<String, Object?> _amount(String asset, int units) => {'asset': asset, 'amount': Money(asset, units).toGateway()};
}

/// What goes back to somebody's cards, as the pretend gateway keeps it.
typedef KeptOfferBack = ({String id, int total, DateTime heldUntil, List<Map<String, Object?>> parts});

/// A payment by card, as the pretend gateway keeps it. The amounts are in the smallest unit.
class KeptTopUp {
  KeptTopUp({
    required this.id,
    required this.amount,
    required this.fee,
    required this.tax,
    required this.currency,
    required this.rate,
    required this.charged,
    required this.heldUntil,
  });

  final String id;
  final int amount;
  final int fee;
  final int tax;
  final String currency;
  final int rate;
  final int charged;
  final DateTime heldUntil;
  String status = 'Offered';
  String? number;
  DateTime? answerBy;
  int? triesLeft;
  ({String code, String message})? reason;

  /// How much of [amount] went back.
  int gotBack = 0;

  String get label => 'Visa ····${number!.substring(12)}';

  /// It ends, and the card paid nothing.
  void end(String code, String message) {
    status = 'NotTaken';
    reason = (code: code, message: message);
  }
}
