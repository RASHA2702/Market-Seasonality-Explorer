import 'money.dart';

/// A card that is not real, and what happens with it.
typedef TestCard = ({String number, String meaning});

/// What somebody has to know before they say how much they want to add with a card.
final class TopUpTerms {
  const TopUpTerms({
    required this.currencies,
    required this.leastAtOnce,
    required this.mostNow,
    required this.mostInAMonth,
    required this.addedThisMonth,
    required this.feePercent,
    required this.taxPercent,
    required this.testCards,
    required this.testBankCode,
  });

  /// Only the sandbox has test cards. This app takes no others, so it cannot read the terms of a gateway without them.
  factory TopUpTerms.read(Map<String, dynamic> answer) {
    final test = answer['test'] as Map<String, dynamic>;
    return TopUpTerms(
      currencies: [for (final code in answer['currencies'] as List<dynamic>) code as String],
      leastAtOnce: Money.read(answer['leastAtOnce']),
      mostNow: Money.read(answer['mostNow']),
      mostInAMonth: Money.read(answer['mostInAMonth']),
      addedThisMonth: Money.read(answer['addedThisMonth']),
      feePercent: _short(answer['feePercent'] as String),
      taxPercent: _short(answer['taxPercent'] as String),
      testCards: [
        for (final card in (test['cards'] as List<dynamic>).cast<Map<String, dynamic>>())
          (number: card['number'] as String, meaning: card['meaning'] as String),
      ],
      testBankCode: test['bankCode'] as String,
    );
  }

  /// What a card can pay in: `USD`, `GBP` and so on.
  final List<String> currencies;

  final Money leastAtOnce;

  /// What still fits, both into the wallet and into this month.
  final Money mostNow;

  /// The most in a calendar month in India, and how much of it there was so far.
  final Money mostInAMonth;
  final Money addedThisMonth;

  /// Our fee in hundredths of what is added, and the tax in hundredths of the fee.
  final String feePercent;
  final String taxPercent;

  final List<TestCard> testCards;

  /// The code that the bank of a test card wants.
  final String testBankCode;

  /// `2` rather than `2.00`.
  static String _short(String percent) => percent.contains('.') ? percent.replaceFirst(RegExp(r'\.?0+$'), '') : percent;
}

/// How far a payment by card has got.
enum TopUpStatus {
  /// This is what it would cost. Nobody has agreed to it.
  offered,

  /// The bank is asked, or the money moves.
  underWay,

  /// The bank wants a code.
  awaitingCode,

  /// The money is in the wallet.
  added,

  /// It ended, and the card paid nothing.
  notTaken,

  /// The card had paid, but the money could not go into the wallet any more. All of it goes back, and then is back.
  returning,
  returned;

  /// Whether the money does not get into the wallet any more.
  bool get isLost => this == notTaken || this == returning || this == returned;

  /// Whether that is so, and nothing more happens.
  bool get cameToNothing => isLost && this != returning;
}

/// Money that somebody adds with a card.
final class TopUp {
  const TopUp({
    required this.id,
    required this.status,
    required this.amount,
    required this.fee,
    required this.tax,
    required this.total,
    required this.rate,
    required this.charged,
    required this.heldUntil,
    this.card,
    this.answerBy,
    this.triesLeft,
    this.why,
  });

  factory TopUp.read(Map<String, dynamic> answer) {
    final amount = Money.read(answer['amount']);
    final status = switch (answer['status']) {
      'Offered' => TopUpStatus.offered,
      'UnderWay' => TopUpStatus.underWay,
      'AwaitingCode' => TopUpStatus.awaitingCode,
      'Added' => TopUpStatus.added,
      'NotTaken' => TopUpStatus.notTaken,
      'Returning' => TopUpStatus.returning,
      'Returned' => TopUpStatus.returned,
      final status => throw FormatException('Unknown status', status),
    };
    final card = status == TopUpStatus.offered ? null : answer['card'] as Map<String, dynamic>;
    return TopUp(
      id: answer['topUpId'] as String,
      status: status,
      amount: amount,
      fee: Money.read(answer['fee']),
      tax: Money.read(answer['tax']),
      total: Money.read(answer['total']),
      rate: Money.fromGateway(amount.asset, answer['rate'] as String),
      charged: Money.read(answer['charged']),
      heldUntil: DateTime.parse(answer['heldUntil'] as String),
      card: card?['label'] as String?,
      answerBy: card == null ? null : DateTime.parse(card['answerBy'] as String),
      triesLeft: card?['triesLeft'] as int?,
      why: status.isLost ? (answer['reason'] as Map<String, dynamic>)['message'] as String : null,
    );
  }

  final String id;
  final TopUpStatus status;

  /// What goes into the wallet, and what comes on top of it.
  final Money amount;
  final Money fee;
  final Money tax;
  final Money total;

  /// What the card pays for [total], and what one unit of its currency is worth here.
  final Money charged;
  final Money rate;

  /// Until when somebody can agree to this.
  final DateTime heldUntil;

  /// The card by its brand and its last digits. Null as long as this is an offer, and never after that.
  final String? card;

  /// Until when the bank waits for its code, and how often a wrong one can still be tried.
  final DateTime? answerBy;
  final int? triesLeft;

  /// Why the money does not get into the wallet and what becomes of it, as the gateway words it. There is a reason whenever it does not.
  final String? why;
}

/// What goes back for one payment by card.
final class SentBack {
  const SentBack({required this.card, required this.amount, required this.returned, required this.rate});

  factory SentBack.read(Map<String, dynamic> answer) {
    final amount = Money.read(answer['amount']);
    return SentBack(
      card: answer['card'] as String,
      amount: amount,
      returned: Money.read(answer['returned']),
      rate: Money.fromGateway(amount.asset, answer['rate'] as String),
    );
  }

  /// The card by its brand and its last digits.
  final String card;

  /// What leaves the wallet, and what the card gets for it.
  final Money amount;
  final Money returned;

  /// What one unit of the card's currency costs here.
  final Money rate;
}

/// What is left in a wallet, to go back to the cards it came from.
final class SendBack {
  const SendBack({
    required this.id,
    required this.isDone,
    required this.total,
    required this.stays,
    required this.heldUntil,
    required this.parts,
  });

  factory SendBack.read(Map<String, dynamic> answer) => SendBack(
    id: answer['offerId'] as String,
    isDone: switch (answer['status']) {
      'Returned' => true,
      'Offered' || 'Returning' => false,
      final status => throw FormatException('Unknown status', status),
    },
    total: Money.read(answer['total']),
    stays: answer['stays'] == null ? null : Money.read(answer['stays']),
    heldUntil: DateTime.parse(answer['heldUntil'] as String),
    parts: [for (final part in answer['parts'] as List<dynamic>) SentBack.read(part as Map<String, dynamic>)],
  );

  final String id;

  /// Whether all the cards have their money.
  final bool isDone;

  /// What leaves the wallet, and what no card can take. The latter is said with the offer only.
  final Money total;
  final Money? stays;

  /// Until when somebody can agree to this.
  final DateTime heldUntil;

  /// The last payment first.
  final List<SentBack> parts;
}
