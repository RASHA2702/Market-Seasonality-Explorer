import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/card_money.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/ui/words.dart';

Money rupees(int amount) => Money(Money.rupee, amount * 100);

const maya = Person(email: 'maya@example.com', passport: '0001', visa: '0030');
Wallet holding(int amount) => Wallet(person: maya, balance: rupees(amount), mostItMayHold: rupees(200000));
final wallet = holding(1500);

/// What the gateway says before money is added: this much fits now, and this much was added this month.
TopUpTerms terms({required int mostNow, int addedThisMonth = 0}) => TopUpTerms(
  currencies: const ['USD'],
  leastAtOnce: rupees(500),
  mostNow: rupees(mostNow),
  mostInAMonth: rupees(200000),
  addedThisMonth: rupees(addedThisMonth),
  feePercent: '2',
  taxPercent: '18',
  testCards: const [(number: '4000008260000000', meaning: 'approved')],
  testBankCode: '123456',
);

void main() {
  test('An amount for a shop is checked before it is sent', () {
    expect(sayAmount(null, wallet), 'Enter an amount like ₹1,500.00.');
    expect(sayAmount(rupees(0), wallet), 'Enter more than ₹0.');
    expect(sayAmount(rupees(1500), wallet), isNull);
    expect(sayAmount(const Money(Money.rupee, 150001), wallet), 'You have ₹1,500.00. Enter that or less.');
  });

  test('An amount to add is checked before it is sent, and what limits it is said', () {
    final room = terms(mostNow: 198500);
    String? say(Money? amount) => sayAmountToAdd(amount, room, wallet);

    expect(say(null), 'Enter an amount like ₹1,500.00.');
    expect(say(const Money(Money.rupee, 49999)), 'Enter ₹500.00 or more.');
    expect([say(rupees(500)), say(rupees(198500))], [null, null]);
    expect(say(const Money(Money.rupee, 19850001)), 'This wallet may hold ₹2,00,000.00. Enter ₹1,98,500.00 or less.');
    expect(
      sayAmountToAdd(rupees(40000), terms(mostNow: 30000, addedThisMonth: 170000), wallet),
      'You can add ₹2,00,000.00 in one month. Enter ₹30,000.00 or less.',
    );
  });

  test('How much can be added at once is said, with other groups of digits explained', () {
    expect(sayRange(terms(mostNow: 99999)), 'From ₹500 to ₹99,999.');
    expect(sayRange(terms(mostNow: 198500)), 'From ₹500 to ₹1,98,500. 1,98,500 is how India writes 198,500.');
  });

  test('That nothing can be added now is said, and whether the wallet or the month is full', () {
    expect(sayWhyNothingFits(terms(mostNow: 500), holding(199500)), isNull);
    expect(sayWhyNothingFits(terms(mostNow: 0), holding(200000)), 'This wallet is full. It may hold ₹2,00,000.00.');
    expect(
      sayWhyNothingFits(terms(mostNow: 499), holding(199501)),
      'There is room for only ₹499.00, and the least you can add at once is ₹500.00.',
    );
    expect(
      sayWhyNothingFits(terms(mostNow: 0, addedThisMonth: 200000), wallet),
      'You have added ₹2,00,000.00 this month, and that is the most. You can add money again next month.',
    );
    expect(
      sayWhyNothingFits(terms(mostNow: 100, addedThisMonth: 199900), wallet),
      'You can add only ₹100.00 more this month, and the least at once is ₹500.00. You can add money again next month.',
    );
  });

  test('Why a shop could not be paid is said in words', () {
    String say(String code) => sayRefusal(Refused(code), wallet);

    expect(say('NOT_ENOUGH_MONEY'), 'You have ₹1,500.00. Enter that or less.');
    expect(say('TOO_MANY_REQUESTS'), 'That was a lot in a short time. Wait a minute, then try again.');
    expect(say('WALLET_BUSY'), 'The wallet is busy. Try again in a moment.');
    for (final code in ['WALLET_FROZEN', 'PAPERS_NOT_APPROVED', 'VISA_OVER']) {
      expect(say(code), 'This wallet cannot pay just now.', reason: code);
    }
    expect(say('INVALID_SHOP'), 'This was not accepted (INVALID_SHOP).');
  });

  test('Why money could not go from a card to the wallet, or back, is said in words', () {
    const testCardsOnly = 'Enter the number of one of the cards to try. Real cards are not taken.';
    for (final (code, said) in const [
      ('TEST_CARDS_ONLY', testCardsOnly),
      ('INVALID_CARD_NUMBER', testCardsOnly),
      ('INVALID_EXPIRY', 'The card cannot be used with this date. Check the month and the year.'),
      ('INVALID_SECURITY_CODE', 'Enter the 3 digits.'),
      ('CARD_COUNTRY_NOT_ACCEPTED', 'This card is from India. Use one from another country. Nothing was charged.'),
      ('TOO_MANY_CARD_TRIES', 'That was a lot of tries for one day. Nothing was charged. Try again tomorrow.'),
      ('TOP_UP_IN_PROGRESS', 'What you added last is still on its way. Try again in a few minutes.'),
      ('WALLET_FULL', 'That is more than you can add now. Nothing was charged. Start again with less.'),
      ('MONTHLY_LIMIT', 'That is more than you can add now. Nothing was charged. Start again with less.'),
      ('PRICE_STALE', 'There is no exchange rate just now. Try again in a few minutes.'),
      ('NOTHING_TO_SEND_BACK', 'What is in your wallet did not come from a card, so it cannot go back to one.'),
      ('PAPERS_NOT_APPROVED', 'Your passport and visa are not approved, so nothing can go in or out. Speak to our staff about it.'),
      ('WALLET_FROZEN', 'This wallet is frozen, so nothing can go in or out.'),
    ]) {
      expect(sayProblem(Refused(code)), said, reason: code);
    }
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

  test('What somebody enters from a card is checked before it is sent', () {
    final cards = terms(mostNow: 500).testCards;
    expect(sayCardNumber('4000 0082 6000 0000', cards), isNull);
    for (final typed in ['', '4000 0082 6000', '4000 0082 6000 0001']) {
      expect(sayCardNumber(typed, cards), 'Enter the number of one of the cards to try. Real cards are not taken.', reason: typed);
    }
    expect([sayExpiry('04/29'), sayExpiry('13/29')], [null, 'Enter the month and the year, such as 04/29.']);
    expect(saySecurityCode('123'), isNull);
    for (final typed in ['', '12', '1234', '12a']) {
      expect(saySecurityCode(typed), 'Enter the 3 digits.', reason: typed);
    }
    expect([sayBankCode('123456'), sayBankCode('1'), sayBankCode(' ')], [null, null, 'Enter the code.'], reason: 'banks differ');
  });

  test('What a card pays in is said by its name', () {
    expect(
      [
        for (final code in const ['USD', 'GBP', 'EUR', 'AUD', 'CAD', 'JPY']) sayCurrency(code),
      ],
      ['US dollars', 'British pounds', 'Euros', 'Australian dollars', 'Canadian dollars', 'JPY'],
    );
  });

  test('Where money came from or went to is said without the dots of a card', () {
    String say(MovementKind kind, String description) =>
        sayMovement(Movement(number: 1, kind: kind, amount: rupees(5), description: description, at: DateTime(2026)));

    expect(sayCard('Visa ····0000'), 'Visa ending in 0000');
    expect(say(MovementKind.added, 'Visa ····0000'), 'Visa ending in 0000');
    expect(say(MovementKind.sentBack, 'Visa ····0000'), 'Back to Visa ending in 0000');
    expect(say(MovementKind.paid, 'Asha’s ····Tea Stall'), 'Asha’s ····Tea Stall', reason: 'a shop is called what it is called');
    expect(say(MovementKind.added, 'Test money'), 'Test money', reason: 'an old wallet may have some');
  });

  test('Where a payment by card stands is said, and what comes next', () {
    TopUp topUp(TopUpStatus status) => TopUp(
      id: 'a',
      status: status,
      amount: rupees(5000),
      fee: rupees(100),
      tax: rupees(18),
      total: rupees(5118),
      rate: const Money(Money.rupee, 838983, decimals: 4),
      charged: const Money('USD', 6101),
      heldUntil: DateTime(2026),
      card: 'Visa ····3184',
      why: 'There is not enough money on this card.',
    );

    expect(sayTopUp(topUp(TopUpStatus.awaitingCode), until: '21:20'), (
      line: 'Your bank wants a code',
      more: 'After that, your Visa ending in 3184 can pay USD 61.01 for ₹5,000.00. The bank waits until 21:20.',
    ));
    expect(sayTopUp(topUp(TopUpStatus.underWay), until: ''), (
      line: '₹5,000.00 is on its way',
      more: 'Your Visa ending in 3184 pays USD 61.01 for it. That can take a few minutes.',
    ));
    for (final status in [TopUpStatus.notTaken, TopUpStatus.returning, TopUpStatus.returned]) {
      expect(sayTopUp(topUp(status), until: ''), (
        line: '₹5,000.00 was not added',
        more: 'There is not enough money on this card.',
      ), reason: status.name);
    }
  });

  test('Why no money can go in or out is said, and since when a wallet is frozen', () {
    final now = DateTime(2026, 12, 28, 21, 20);
    String say(Hurdle hurdle, [DateTime? at, int left = 0]) => sayHurdle(
      hurdle,
      Wallet(
        person: Person(email: maya.email, passport: '0001', visa: '0030', frozenAt: at),
        balance: rupees(left),
        mostItMayHold: rupees(200000),
      ),
      now: now,
    );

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
    expect(say(Hurdle.visaOver), 'Your visa has ended. Enter your new one to go on.');
    expect(
      say(Hurdle.visaOver, null, 5),
      'Your visa has ended, so you can neither add money nor pay. Send back what is left, or enter your new visa to go on.',
    );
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
