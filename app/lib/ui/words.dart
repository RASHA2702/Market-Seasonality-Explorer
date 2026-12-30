import '../data/card_details.dart';
import '../data/card_money.dart';
import '../data/money.dart';
import '../data/test_people.dart';
import '../data/wallet_api.dart';

const String noAnswer = 'No answer came. Check your connection, then try again.';

/// Why something could not be done that somebody asked for, other than paying a shop.
String sayProblem(WalletProblem problem) => switch (problem) {
  Refused(code: 'SIGN_IN_FAILED') =>
    'That address and password do not belong together. Check both. A test server that was started again may have forgotten you: then sign up '
        'once more.',
  Refused(code: 'CODE_NOT_VALID') => 'That is not the code. Enter the 6 digits from the latest mail.',
  Refused(code: 'CODE_NO_LONGER_WORKS') => 'This code no longer works. Ask for a new one.',
  Refused(code: 'TOO_MANY_CODES') => 'Too many codes were sent to this address. Wait an hour, or use the latest one.',
  Refused(code: 'SIGN_IN_PAUSED') => 'Too many wrong codes were entered, so nobody can sign in for up to 15 minutes. Try again then.',
  Refused(code: 'WALLET_EXISTS') => 'This address has a wallet by now. Sign in to it instead.',
  Refused(code: 'PAPERS_NOT_FOUND') => 'No passport and visa with these numbers belong together. Check both.',
  Refused(code: 'UNDER_AGE') => 'Only somebody who is 18 or older can have a wallet.',
  Refused(code: 'VISA_OVER') => 'This visa has ended. Enter one that has not.',
  Refused(code: 'TOO_MANY_PAPERS') => 'That was a lot of tries for one day. Try again tomorrow.',
  Refused(code: 'PAPERS_CHECK_UNAVAILABLE') => 'Papers cannot be checked just now, and nothing was kept. Try again later.',
  Refused(code: 'TEST_CARDS_ONLY' || 'INVALID_CARD_NUMBER') => _testCardsOnly,
  Refused(code: 'INVALID_EXPIRY') => 'The card cannot be used with this date. Check the month and the year.',
  Refused(code: 'INVALID_SECURITY_CODE') => _threeDigits,
  Refused(code: 'CARD_COUNTRY_NOT_ACCEPTED') => 'This card is from India. Use one from another country. Nothing was charged.',
  Refused(code: 'TOO_MANY_CARD_TRIES') => 'That was a lot of tries for one day. Nothing was charged. Try again tomorrow.',
  Refused(code: 'TOP_UP_IN_PROGRESS') => 'What you added last is still on its way. Try again in a few minutes.',
  Refused(code: 'WALLET_FULL' || 'MONTHLY_LIMIT') => 'That is more than you can add now. Nothing was charged. Start again with less.',
  Refused(code: 'PRICE_STALE') => 'There is no exchange rate just now. Try again in a few minutes.',
  Refused(code: 'NOTHING_TO_SEND_BACK') => 'What is in your wallet did not come from a card, so it cannot go back to one.',
  Refused(code: 'PAPERS_NOT_APPROVED') =>
    'Your passport and visa are not approved, so nothing can go in or out. Speak to our staff about it.',
  Refused(code: 'WALLET_FROZEN') => 'This wallet is frozen, so nothing can go in or out.',
  Refused(code: 'TOO_MANY_REQUESTS' || 'TOO_MANY_ATTEMPTS') => _tooOften,
  Refused(code: 'SIGN_IN_BUSY') => 'Many people are signing in just now. Wait a few seconds, then try again.',
  Refused(code: 'WALLET_BUSY') => _busy,
  Refused(:final code) => _notAccepted(code),
  _ => noAnswer,
};

const _tooOften = 'That was a lot in a short time. Wait a minute, then try again.';
const _busy = 'The wallet is busy. Try again in a moment.';

String _notAccepted(String code) => 'This was not accepted ($code).';

/// What is wrong with what somebody typed, before it is sent; null if it can be.
String? sayAddress(String typed) =>
    isTestAddress(typed) ? null : 'Make up an address that ends in @example.com, such as maya@example.com. Real ones are not taken.';

String? sayNewPassword(String typed) => typed.length < 12 ? 'Use 12 characters or more.' : null;

String? sayPassword(String typed) => typed.isEmpty ? 'Enter the password.' : null;

String? sayCode(String typed) => RegExp(r'^\d{6}$').hasMatch(typed.replaceAll(' ', '')) ? null : 'Enter the 6 digits.';

String? sayPassport(String typed) =>
    readTestPassport(typed) == null ? 'Enter TEST and 5 digits, such as TEST00001. Real passports are not taken.' : null;

String? sayVisa(String typed) =>
    readTestVisa(typed) == null ? 'Enter VISA and 5 digits, such as VISA00030. Real visas are not taken.' : null;

/// What is wrong with what somebody typed from a card.
String? sayCardNumber(String typed, List<TestCard> cards) => readTestCard(typed, cards) == null ? _testCardsOnly : null;

String? sayExpiry(String typed) => readExpiry(typed) == null ? 'Enter the month and the year, such as 04/29.' : null;

String? saySecurityCode(String typed) => RegExp(r'^\d{3}$').hasMatch(typed) ? null : _threeDigits;

String? sayBankCode(String typed) => typed.trim().isEmpty ? 'Enter the code.' : null;

const _testCardsOnly = 'Enter the number of one of the cards to try. Real cards are not taken.';
const _threeDigits = 'Enter the 3 digits.';

/// Why somebody can neither add money nor pay, and what they can do about it.
String sayHurdle(Hurdle hurdle, Wallet wallet, {required DateTime now}) {
  final person = wallet.person;
  final papers = 'your passport ending in ${person.passport} and your visa ending in ${person.visa}';
  final since = person.frozenAt == null ? '' : ' ${sayWhen(person.frozenAt!.toLocal(), now: now)}';
  return switch (hurdle) {
    Hurdle.frozenByStaff => 'We froze this wallet$since. No money can go in or out. Speak to our staff about it.',
    Hurdle.frozen => 'You froze this wallet$since. No money can go in or out.',
    Hurdle.noPapers => 'Money can go in and out once we know who you are.',
    Hurdle.underReview => 'We have $papers. Show both to our staff when you arrive in India. After that, money can go in and out.',
    Hurdle.notAccepted => 'We could not accept $papers. Enter them again, or speak to our staff.',
    Hurdle.visaOver when wallet.balance.isZero => 'Your visa has ended. Enter your new one to go on.',
    Hurdle.visaOver =>
      'Your visa has ended, so you can neither add money nor pay. Send back what is left, or enter your new visa to go on.',
  };
}

/// What the gateway's refusal of a payment to a shop means. It may be about a second try, so it says nothing about the first.
String sayRefusal(Refused refused, Wallet wallet) => switch (refused.code) {
  'NOT_ENOUGH_MONEY' => 'You have ${wallet.balance}. Enter that or less.',
  'WALLET_FROZEN' || 'PAPERS_NOT_APPROVED' || 'VISA_OVER' => 'This wallet cannot pay just now.',
  'TOO_MANY_REQUESTS' => _tooOften,
  'WALLET_BUSY' => _busy,
  final code => _notAccepted(code),
};

/// What is wrong with an amount to pay, before it is sent; null if it can be.
String? sayAmount(Money? amount, Wallet wallet) {
  if (amount == null) {
    return 'Enter an amount like ${wallet.balance.whole(1500)}.';
  }
  if (amount.isZero) {
    return 'Enter more than ${amount.short}.';
  }
  return amount > wallet.balance ? sayRefusal(const Refused('NOT_ENOUGH_MONEY'), wallet) : null;
}

/// Why somebody can add nothing now; null if they can.
String? sayWhyNothingFits(TopUpTerms terms, Wallet wallet) {
  final (most, least) = (terms.mostNow, terms.leastAtOnce);
  if (most.compareTo(least) >= 0) {
    return null;
  }
  if (_isUpToTheMonth(terms, wallet)) {
    final soFar = most.isZero
        ? 'You have added ${terms.addedThisMonth} this month, and that is the most.'
        : 'You can add only $most more this month, and the least at once is $least.';
    return '$soFar You can add money again next month.';
  }
  return most.isZero
      ? 'This wallet is full. It may hold ${wallet.mostItMayHold}.'
      : 'There is room for only $most, and the least you can add at once is $least.';
}

/// How much somebody can add at once.
String sayRange(TopUpTerms terms) =>
    ['From ${terms.leastAtOnce.short} to ${terms.mostNow.short}.', ?terms.mostNow.inOtherCountries].join(' ');

/// What is wrong with an amount to add, before it is sent; null if it can be.
String? sayAmountToAdd(Money? amount, TopUpTerms terms, Wallet wallet) {
  if (amount == null) {
    return 'Enter an amount like ${terms.leastAtOnce.whole(1500)}.';
  }
  if (terms.leastAtOnce > amount) {
    return 'Enter ${terms.leastAtOnce} or more.';
  }
  if (amount > terms.mostNow) {
    final limit = _isUpToTheMonth(terms, wallet)
        ? 'You can add ${terms.mostInAMonth} in one month.'
        : 'This wallet may hold ${wallet.mostItMayHold}.';
    return '$limit Enter ${terms.mostNow} or less.';
  }
  return null;
}

/// Whether the month sets how much can be added now. Otherwise it is the room in the wallet.
bool _isUpToTheMonth(TopUpTerms terms, Wallet wallet) => wallet.mostItMayHold > wallet.balance + terms.mostNow;

/// What a card pays in.
String sayCurrency(String code) => switch (code) {
  'USD' => 'US dollars',
  'GBP' => 'British pounds',
  'EUR' => 'Euros',
  'AUD' => 'Australian dollars',
  'CAD' => 'Canadian dollars',
  _ => code,
};

/// A card, for which the gateway writes `Visa ····0000`.
String sayCard(String label) => label.replaceFirst(RegExp(r'\s*·+'), ' ending in ');

/// Where a payment by card stands that is not in the wallet: in a line, and what more there is to say. [until] is when its bank stops waiting.
({String line, String more}) sayTopUp(TopUp topUp, {required String until}) => switch (topUp.status) {
  TopUpStatus.awaitingCode => (
    line: 'Your bank wants a code',
    more: 'After that, your ${sayCard(topUp.card!)} can pay ${topUp.charged} for ${topUp.amount}. The bank waits until $until.',
  ),
  final status when status.isLost => (line: '${topUp.amount} was not added', more: topUp.why!),
  _ => (
    line: '${topUp.amount} is on its way',
    more: 'Your ${sayCard(topUp.card!)} pays ${topUp.charged} for it. That can take a few minutes.',
  ),
};

/// Where the money of a movement came from or went to.
String sayMovement(Movement movement) => switch (movement.kind) {
  MovementKind.added => sayCard(movement.description),
  MovementKind.sentBack => 'Back to ${sayCard(movement.description)}',
  MovementKind.paid => movement.description,
};

/// `Today`, `Yesterday`, `Friday 26 December`, and with the year if it is another one.
String sayDay(DateTime day, {required DateTime now}) {
  // Days are compared as dates, because a day in a country with summer time can have 23 or 25 hours.
  final ago = DateTime.utc(now.year, now.month, now.day).difference(DateTime.utc(day.year, day.month, day.day)).inDays;
  return switch (ago) {
    0 => 'Today',
    1 => 'Yesterday',
    _ => sayDate(day, now: now),
  };
}

/// `today`, `yesterday` or `on Friday 26 December`, within a sentence.
String sayWhen(DateTime day, {required DateTime now}) => switch (sayDay(day, now: now)) {
  'Today' => 'today',
  'Yesterday' => 'yesterday',
  final date => 'on $date',
};

/// `Friday 26 December`, and with the year if it is another one.
String sayDate(DateTime day, {required DateTime now}) =>
    '${_days[day.weekday - 1]} ${day.day} ${_months[day.month - 1]}${day.year == now.year ? '' : ' ${day.year}'}';

const _days = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
const _months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
