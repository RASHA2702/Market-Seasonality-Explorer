import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/card_details.dart';

import 'pretend_cards.dart';

void main() {
  const cards = [(number: british, meaning: 'approved'), (number: german, meaning: 'the bank asks for a code')];

  test('Only the number of a test card is read, however it is written', () {
    for (final typed in [german, '4000 0027 6000 3184', '4000-0027-6000-3184', ' 40000027 60003184 ']) {
      expect(readTestCard(typed, cards), german, reason: typed);
    }
    for (final typed in ['', '4000', '4000 0027 6000 3185', '4000 0027 6000 3184 0', american]) {
      expect(readTestCard(typed, cards), isNull, reason: 'it may be a real one: $typed');
    }
    expect(readTestCard(british, const []), isNull);
  });

  test('A date is read as it stands on a card, with two digits for the year or four', () {
    for (final typed in ['0429', '04/29', '4/29', ' 4 / 29 ', '429', '04/2029', '042029', '4.2029']) {
      expect(readExpiry(typed), (month: 4, year: 2029), reason: typed);
    }
    expect([readExpiry('0126'), readExpiry('12/99')], [(month: 1, year: 2026), (month: 12, year: 2099)]);
    for (final typed in ['', '4', '04', '04/2', '04/202', '04/20299', '00/29', '13/29', 'April 2029']) {
      expect(readExpiry(typed), isNull, reason: typed);
    }
  });

  test('A number is written in groups of four', () {
    expect(
      [writeCardNumber(''), writeCardNumber('400'), writeCardNumber('4000'), writeCardNumber('40000'), writeCardNumber(british)],
      ['', '400', '4000', '4000 0', '4000 0082 6000 0000'],
    );
  });

  test('A month gets its zero as soon as it can be no other', () {
    for (final (typed, written) in const [
      ('', ''),
      ('0', '0'),
      ('1', '1'),
      ('4', '04'),
      ('9', '09'),
      ('04', '04'),
      ('12', '12'),
      ('1/', '01'),
      ('1/2', '01/2'),
      ('122', '12/2'),
      ('0429', '04/29'),
      ('429', '04/29'),
      ('04/2029', '04/2029'),
    ]) {
      expect(writeExpiry(typed), written, reason: typed);
    }
  });

  group('While somebody types', () {
    TextEditingValue read(String text) => TextEditingValue(
      text: text.replaceFirst('|', ''),
      selection: TextSelection.collapsed(offset: text.indexOf('|')),
    );

    /// What stands in the field after an edit. The `|` is the cursor.
    String after(AsOnACard format, String before, String typed) {
      final now = format.formatEditUpdate(read(before), read(typed));
      return now.text.replaceRange(now.selection.baseOffset, now.selection.baseOffset, '|');
    }

    test('the number gets its spaces, and the cursor stays where it was among the digits', () {
      const number = AsOnACard.number();
      for (final (before, typed, now) in const [
        ('|', '4|', '4|'),
        ('4000|', '40005|', '4000 5|'),
        ('4000 5|', '4000 5x|', '4000 5|'),
        ('|', '4000008260000000|', '4000 0082 6000 0000|'), // it was pasted
        ('4000| 0082', '40009| 0082', '4000 9|008 2'),
        ('|4000 0082', '9|4000 0082', '9|400 0008 2'),
        ('40|00 0082', '409|00 0082', '409|0 0008 2'),
      ]) {
        expect(after(number, before, typed), now, reason: '$before became $typed');
      }
    });

    test('whoever deletes gets past what stands between the digits', () {
      const number = AsOnACard.number();
      expect(after(number, '4000 5|', '4000 |'), '4000|');
      expect(after(number, '4000 0|082', '4000 |082'), '4000| 082');
      expect(after(number, '4000 |0082', '4000|0082'), '4000| 0082', reason: 'the space comes back, and the next digit goes the next time');
      expect(after(number, '4|', '|'), '|');
      const expiry = AsOnACard.expiry();
      expect(after(expiry, '04/2|', '04/|'), '04|');
      expect(after(expiry, '04|', '0|'), '0|');
      expect(after(expiry, '04/|29', '04|29'), '04|/29');
    });

    test('so does whoever deletes forwards', () {
      const number = AsOnACard.number();
      expect(after(number, '4000| 0082', '4000|0082'), '4000 |0082', reason: 'the space comes back, and the next digit goes the next time');
      expect(after(number, '4000 |0082', '4000 |082'), '4000 |082');
      expect(after(const AsOnACard.expiry(), '04|/29', '04|29'), '04/|29');
    });

    test('a digit that was just typed goes at the first press of Backspace', () {
      const number = AsOnACard.number();
      expect(after(number, '400|0 0082', '4001|0 0082'), '4001| 0008 2');
      expect(after(number, '4001| 0008 2', '400| 0008 2'), '400|0 0082');
    });

    test('no more digits than a card can have are taken', () {
      const longest = '4000 0082 6000 0000 123';
      const longestDate = '04/2029';
      expect(after(const AsOnACard.number(), '4000 0082 6000 0000 12|', '4000 0082 6000 0000 123|'), '$longest|');
      expect(after(const AsOnACard.number(), '$longest|', '${longest}4|'), '$longest|');
      expect(after(const AsOnACard.expiry(), '04/202|', '04/2029|'), '$longestDate|');
      expect(after(const AsOnACard.expiry(), '$longestDate|', '${longestDate}1|'), '$longestDate|');
    });

    test('a field that nobody is in is written all the same', () {
      final now = const AsOnACard.number().formatEditUpdate(TextEditingValue.empty, const TextEditingValue(text: '40000'));
      expect((now.text, now.selection), ('4000 0', const TextSelection.collapsed(offset: 6)));
    });
  });
}
