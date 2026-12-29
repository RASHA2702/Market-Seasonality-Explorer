import '../data/money.dart';
import '../data/wallet_api.dart';

/// Said when the wallet could not be opened or read.
const String noAnswer = 'No answer came. Check your connection, then try again.';

/// What the gateway's refusal means for the person who asked. It may be about a second try, so it says nothing about the first.
String sayRefusal(Refused refused, Wallet wallet) => switch (refused.code) {
  'NOT_ENOUGH_MONEY' => 'You have ${wallet.balance}. Enter that or less.',
  'WALLET_FULL' when wallet.room.isZero => sayRoom(wallet),
  'WALLET_FULL' => 'This wallet may hold ${wallet.mostItMayHold}. Enter ${wallet.room} or less.',
  'TOO_MANY_REQUESTS' => 'That was a lot in a short time. Wait a minute, then try again.',
  'WALLET_BUSY' => 'The wallet is busy. Try again in a moment.',
  final code => 'This was not accepted ($code).',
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

/// `Today`, `Yesterday`, `Friday 26 December`, and with the year if it is another one.
String sayDay(DateTime day, {required DateTime now}) {
  // Days are compared as dates, because a day in a country with summer time can have 23 or 25 hours.
  final ago = DateTime.utc(now.year, now.month, now.day).difference(DateTime.utc(day.year, day.month, day.day)).inDays;
  return switch (ago) {
    0 => 'Today',
    1 => 'Yesterday',
    _ => '${_days[day.weekday - 1]} ${day.day} ${_months[day.month - 1]}${day.year == now.year ? '' : ' ${day.year}'}',
  };
}

const _days = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
const _months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
