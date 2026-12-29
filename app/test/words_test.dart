import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/ui/words.dart';

Money rupees(int amount) => Money(Money.rupee, amount * 100);

final wallet = Wallet(holder: 'Test visitor 0001', balance: rupees(1500), mostItMayHold: rupees(200000));

void main() {
  test('An amount is checked before it is sent', () {
    String? paying(Money? amount) => sayAmount(amount, wallet, paying: true);
    String? adding(Money? amount) => sayAmount(amount, wallet, paying: false);

    expect(paying(null), 'Enter an amount like ₹1,500.00.');
    expect(paying(rupees(0)), 'Enter more than ₹0.');
    expect(paying(rupees(1500)), isNull);
    expect(paying(const Money(Money.rupee, 150001)), 'You have ₹1,500.00. Enter that or less.');
    expect(adding(rupees(198500)), isNull);
    expect(adding(const Money(Money.rupee, 19850001)), 'This wallet may hold ₹2,00,000.00. Enter ₹1,98,500.00 or less.');
  });

  test('How much can be added is said, and that a wallet is full', () {
    final full = Wallet(holder: 'Test visitor 0001', balance: rupees(200000), mostItMayHold: rupees(200000));

    expect(sayRoom(wallet), 'You can add ₹1,98,500.00 or less.');
    expect(sayRoom(full), 'This wallet is full. It may hold ₹2,00,000.00.');
    expect(sayAmount(rupees(1), full, paying: false), 'This wallet is full. It may hold ₹2,00,000.00.');
  });

  test('A refusal is said in words', () {
    String say(String code) => sayRefusal(Refused(code), wallet);

    expect(say('NOT_ENOUGH_MONEY'), 'You have ₹1,500.00. Enter that or less.');
    expect(say('WALLET_FULL'), 'This wallet may hold ₹2,00,000.00. Enter ₹1,98,500.00 or less.');
    expect(say('TOO_MANY_REQUESTS'), 'That was a lot in a short time. Wait a minute, then try again.');
    expect(say('WALLET_BUSY'), 'The wallet is busy. Try again in a moment.');
    expect(say('INVALID_SHOP'), 'This was not accepted (INVALID_SHOP).');
  });

  test('Days are said as a person would', () {
    final now = DateTime(2026, 12, 28, 0, 30);
    String say(DateTime day) => sayDay(day, now: now);

    expect(say(DateTime(2026, 12, 28)), 'Today');
    expect(say(DateTime(2026, 12, 27, 23, 59)), 'Yesterday');
    expect(say(DateTime(2026, 12, 26, 23, 59)), 'Saturday 26 December');
    expect(say(DateTime(2026, 1, 1)), 'Thursday 1 January');
    expect(say(DateTime(2025, 12, 31)), 'Wednesday 31 December 2025');
    expect(sayDay(DateTime(2027, 1, 1), now: DateTime(2027, 1, 2)), 'Yesterday');
    expect(
      [for (var day = 14; day < 21; day++) say(DateTime(2026, 12, day)).split(' ').first],
      ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'],
    );
    expect(
      [for (var month = 1; month < 12; month++) say(DateTime(2026, month, 3)).split(' ').last],
      ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November'],
    );
  });
}
