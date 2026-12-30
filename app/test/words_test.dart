import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/ui/words.dart';

Money rupees(int amount) => Money(Money.rupee, amount * 100);

const maya = Person(email: 'maya@example.com', passport: '0001', visa: '0030');
final wallet = Wallet(person: maya, balance: rupees(1500), mostItMayHold: rupees(200000));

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
    final full = Wallet(person: maya, balance: rupees(200000), mostItMayHold: rupees(200000));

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
    for (final code in ['WALLET_FROZEN', 'PAPERS_NOT_APPROVED', 'VISA_OVER']) {
      expect(say(code), 'No money can go in or out of this wallet just now.', reason: code);
    }
    expect(say('INVALID_SHOP'), 'This was not accepted (INVALID_SHOP).');
  });

  test('Why somebody cannot get in, or their papers were not taken, is said in words', () {
    const signUpAgain = 'A test server that was started again may have forgotten you: then sign up once more.';
    for (final (code, said) in [
      ('SIGN_IN_FAILED', 'That address and password do not belong together. Check both. $signUpAgain'),
      ('CODE_NOT_VALID', 'That is not the code. Enter the 6 digits from the latest mail.'),
      ('CODE_NO_LONGER_WORKS', 'This code no longer works. Ask for a new one.'),
      ('TOO_MANY_CODES', 'Too many codes were sent to this address. Wait an hour, or use the latest one.'),
      ('SIGN_IN_PAUSED', 'Too many wrong codes were entered, so nobody can sign in for up to 15 minutes. Try again then.'),
      ('WALLET_EXISTS', 'This address has a wallet by now. Sign in to it instead.'),
      ('PAPERS_NOT_FOUND', 'No passport and visa with these numbers belong together. Check both.'),
      ('UNDER_AGE', 'Only somebody who is 18 or older can have a wallet.'),
      ('VISA_OVER', 'This visa has ended. Enter one that has not.'),
      ('TOO_MANY_PAPERS', 'That was a lot of tries for one day. Try again tomorrow.'),
      ('PAPERS_CHECK_UNAVAILABLE', 'Papers cannot be checked just now, and nothing was kept. Try again later.'),
      ('TOO_MANY_REQUESTS', 'That was a lot in a short time. Wait a minute, then try again.'),
      ('TOO_MANY_ATTEMPTS', 'That was a lot in a short time. Wait a minute, then try again.'),
      ('SIGN_IN_BUSY', 'Many people are signing in just now. Wait a few seconds, then try again.'),
      ('WALLET_BUSY', 'The wallet is busy. Try again in a moment.'),
      ('SOMETHING_NEW', 'This was not accepted (SOMETHING_NEW).'),
    ]) {
      expect(sayProblem(Refused(code)), said, reason: code);
    }
    expect(sayProblem(const NoAnswer()), 'No answer came. Check your connection, then try again.');
  });

  test('What somebody enters is checked before it is sent', () {
    expect(sayAddress(' Maya@Example.com '), isNull);
    expect(sayAddress('maya@gmail.com'), endsWith('Real ones are not taken.'));
    expect([sayNewPassword('12 letters.'), sayNewPassword('12 letters..')], ['Use 12 characters or more.', null]);
    expect([sayPassword(''), sayPassword(' ')], ['Enter the password.', null]);
    for (final typed in ['482901', '482 901', ' 482901 ']) {
      expect(sayCode(typed), isNull, reason: typed);
    }
    for (final typed in ['', '48290', '4829011', '48290a']) {
      expect(sayCode(typed), 'Enter the 6 digits.', reason: typed);
    }
    expect([sayPassport('test 00001'), sayVisa('visa-00030')], [null, null]);
    expect(sayPassport('VISA00030'), 'Enter TEST and 5 digits, such as TEST00001. Real passports are not taken.');
    expect(sayVisa('TEST00001'), 'Enter VISA and 5 digits, such as VISA00030. Real visas are not taken.');
  });

  test('Why no money can go in or out is said, and since when a wallet is frozen', () {
    final now = DateTime(2026, 12, 28, 21, 20);
    Person frozen(DateTime? at) => Person(email: maya.email, passport: '0001', visa: '0030', frozenAt: at);
    String say(Hurdle hurdle, [DateTime? at]) => sayHurdle(hurdle, frozen(at), now: now);

    expect(say(Hurdle.frozen, DateTime(2026, 12, 28).toUtc()), 'You froze this wallet today. No money can go in or out.');
    expect(say(Hurdle.frozen, DateTime(2026, 12, 27, 23, 59).toUtc()), 'You froze this wallet yesterday. No money can go in or out.');
    expect(
      say(Hurdle.frozenByStaff, DateTime(2025, 12, 31)),
      'We froze this wallet on Wednesday 31 December 2025. No money can go in or out. Speak to our staff about it.',
    );
    expect(say(Hurdle.frozen), 'You froze this wallet. No money can go in or out.');
    expect(say(Hurdle.noPapers), 'Money can go in and out once we know who you are.');
    expect(
      say(Hurdle.underReview),
      'We have your passport ending in 0001 and your visa ending in 0030. Show both to our staff when you arrive in India. '
      'After that, money can go in and out.',
    );
    expect(
      say(Hurdle.notAccepted),
      'We could not accept your passport ending in 0001 and your visa ending in 0030. Enter them again, or speak to our staff.',
    );
    expect(say(Hurdle.visaOver), 'Your visa has ended, so no money can go in or out. Enter your new one to go on.');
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
