import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/money.dart';

Money rupees(String amount) => Money.fromGateway(Money.rupee, amount);

void main() {
  test('An amount is read as the gateway writes it, and written back the same', () {
    for (final amount in ['0.00', '0.05', '480.50', '4519.50', '200000.00', '9999999999999.99']) {
      expect(rupees(amount).toGateway(), amount);
    }
    expect(rupees('4519.50').units, 451950);
    expect(Money.fromGateway('JPY', '1500'), const Money('JPY', 1500, decimals: 0));
    expect(Money.fromGateway('KWD', '1.250').toGateway(), '1.250');
  });

  test('What is no amount is refused rather than guessed', () {
    for (final amount in ['', '-5.00', '1,000.00', '1e5', '5.', '.5', ' 5.00', '5.00 ', 'NaN', '99999999999999.00']) {
      expect(() => rupees(amount), throwsFormatException, reason: amount);
    }
  });

  test('Rupees are grouped as in India', () {
    expect(
      ['0.00', '0.05', '999.99', '1000.00', '99999.99', '100000.00', '200000.00', '1234567.89', '1234567890.10'].map((a) => '${rupees(a)}'),
      ['₹0.00', '₹0.05', '₹999.99', '₹1,000.00', '₹99,999.99', '₹1,00,000.00', '₹2,00,000.00', '₹12,34,567.89', '₹1,23,45,67,890.10'],
    );
  });

  test('Other currencies are grouped as elsewhere, and named', () {
    expect('${Money.fromGateway('USD', '1234567.89')}', 'USD 1,234,567.89');
    expect('${Money.fromGateway('JPY', '1500')}', 'JPY 1,500');
  });

  test('Rupees have a sign, and other currencies their name', () {
    expect([rupees('5.00').sign, Money.fromGateway('JPY', '5').sign], ['₹', 'JPY']);
  });

  test('Whole amounts can be said without the paise', () {
    expect(rupees('500.00').short, '₹500');
    expect(rupees('500.50').short, '₹500.50');
    expect(rupees('150000.00').short, '₹1,50,000');
    expect(Money.fromGateway('JPY', '1500').short, 'JPY 1,500');
  });

  test('From one lakh on, the app says how the rest of the world writes it', () {
    expect(rupees('99999.99').inOtherCountries, isNull);
    expect(rupees('100000.00').inOtherCountries, '1,00,000 is how India writes 100,000.');
    expect(rupees('1234567.89').inOtherCountries, '12,34,567 is how India writes 1,234,567.');
    expect(Money.fromGateway('USD', '200000.00').inOtherCountries, isNull);
  });

  test('What a person types is read, whichever way they group it', () {
    const typed = {
      '20': 2000,
      '20.5': 2050,
      '20.50': 2050,
      ' 20 ': 2000,
      '₹20': 2000,
      '₹ 20': 2000,
      '.5': 50,
      '5.': 500,
      '007': 700,
      '0': 0,
      '1,500': 150000,
      '1,500.25': 150025,
      '150,000': 15000000,
      '1,50,000': 15000000,
      '12,34,567.89': 123456789,
      '1,234,567.89': 123456789,
    };
    typed.forEach((text, units) => expect(Money.tryRead(text, like: rupees('0.00'))?.units, units, reason: text));
  });

  test('What could be meant in two ways is not read', () {
    for (final text in [
      '',
      '.',
      ',',
      '₹',
      'ten',
      '-5',
      '+5',
      '5-',
      '1e3',
      '12,50', // twelve and a half in much of Europe
      '1,5',
      '1.500,00',
      '1,5000',
      ',500',
      '1 500',
      '20.505',
      '1.2.3',
      '1234567890123',
      '٢٠',
    ]) {
      expect(Money.tryRead(text, like: rupees('0.00')), isNull, reason: text);
    }
    expect(Money.tryRead('5.5', like: Money.fromGateway('JPY', '0')), isNull);
    expect(Money.tryRead('5', like: Money.fromGateway('JPY', '0')), const Money('JPY', 5, decimals: 0));
  });

  test('Amounts are added, taken away and compared, but never across currencies', () {
    expect(rupees('100.10') + rupees('0.90'), rupees('101.00'));
    expect(rupees('100.10') - rupees('0.10'), rupees('100.00'));
    expect(rupees('100.10') > rupees('100.09'), isTrue);
    expect(rupees('100.10') > rupees('100.10'), isFalse);
    expect(rupees('1.00').whole(500), rupees('500.00'));
    expect(rupees('0.00').isZero, isTrue);
    expect(rupees('0.01').isZero, isFalse);
    expect(rupees('1.00').hashCode, rupees('1.00').hashCode);
    for (final other in [Money.fromGateway('USD', '1.00'), rupees('1.01'), const Money(Money.rupee, 100, decimals: 3)]) {
      expect(rupees('1.00') == other, isFalse, reason: '$other');
    }
    expect(() => rupees('1.00') - rupees('1.01'), throwsAssertionError, reason: 'there is no less than nothing');
    expect(() => rupees('1.00') + Money.fromGateway('USD', '1.00'), throwsArgumentError);
    expect(() => rupees('1.00') > const Money(Money.rupee, 1, decimals: 0), throwsArgumentError);
  });
}
