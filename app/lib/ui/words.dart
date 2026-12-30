import '../data/money.dart';
import '../data/test_people.dart';
import '../data/wallet_api.dart';

const String noAnswer = 'No answer came. Check your connection, then try again.';

/// Why somebody could not sign up, sign in, freeze a wallet, or have their papers checked.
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

/// Why no money can go in or out of a wallet, and what whoever it belongs to can do about it.
String sayHurdle(Hurdle hurdle, Person person, {required DateTime now}) {
  final papers = 'your passport ending in ${person.passport} and your visa ending in ${person.visa}';
  final since = person.frozenAt == null ? '' : ' ${sayWhen(person.frozenAt!.toLocal(), now: now)}';
  return switch (hurdle) {
    Hurdle.frozenByStaff => 'We froze this wallet$since. No money can go in or out. Speak to our staff about it.',
    Hurdle.frozen => 'You froze this wallet$since. No money can go in or out.',
    Hurdle.noPapers => 'Money can go in and out once we know who you are.',
    Hurdle.underReview => 'We have $papers. Show both to our staff when you arrive in India. After that, money can go in and out.',
    Hurdle.notAccepted => 'We could not accept $papers. Enter them again, or speak to our staff.',
    Hurdle.visaOver => 'Your visa has ended, so no money can go in or out. Enter your new one to go on.',
  };
}

/// What the gateway's refusal means for the person who asked. It may be about a second try, so it says nothing about the first.
String sayRefusal(Refused refused, Wallet wallet) => switch (refused.code) {
  'NOT_ENOUGH_MONEY' => 'You have ${wallet.balance}. Enter that or less.',
  'WALLET_FULL' when wallet.room.isZero => sayRoom(wallet),
  'WALLET_FULL' => 'This wallet may hold ${wallet.mostItMayHold}. Enter ${wallet.room} or less.',
  'WALLET_FROZEN' || 'PAPERS_NOT_APPROVED' || 'VISA_OVER' => 'No money can go in or out of this wallet just now.',
  'TOO_MANY_REQUESTS' => _tooOften,
  'WALLET_BUSY' => _busy,
  final code => _notAccepted(code),
};

/// How much can be added.
String sayRoom(Wallet wallet) =>
    wallet.room.isZero ? 'This wallet is full. It may hold ${wallet.mostItMayHold}.' : 'You can add ${wallet.room} or less.';

/// What is wrong with an amount before it is sent; null if it can be.
String? sayAmount(Money? amount, Wallet wallet, {required bool paying}) {
  if (amount == null) {
    return 'Enter an amount like ${wallet.balance.whole(1500)}.';
  }
  if (amount.isZero) {
    return 'Enter more than ${amount.short}.';
  }
  if (amount > (paying ? wallet.balance : wallet.room)) {
    return sayRefusal(Refused(paying ? 'NOT_ENOUGH_MONEY' : 'WALLET_FULL'), wallet);
  }
  return null;
}

/// Where the money of a movement came from or went to.
String sayMovement(Movement movement) => movement.kind == MovementKind.sentBack ? 'Back to ${movement.description}' : movement.description;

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
