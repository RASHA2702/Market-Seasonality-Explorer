import 'dart:math';

/// This app is for trying a wallet out, so it is used by made-up people only. What could be about a real one is refused here, before it is
/// sent anywhere. The gateway's sandbox takes the same and nothing else.

/// Whether the address is on a domain that is set aside for examples and tests, where nobody has a mailbox.
bool isTestAddress(String typed) => _address.hasMatch(typed.trim());

/// A test passport is `TEST` and five digits, however it is typed. Null if it is not one.
String? readTestPassport(String typed) => _read(typed, _passport);

/// A test visa is `VISA` and five digits, however it is typed. Null if it is not one.
String? readTestVisa(String typed) => _read(typed, _visa);

/// The papers of somebody nothing is found about, in India for another 30 days. Nobody else is likely to have the same.
({String passport, String visa}) makeUpPapers() => (passport: 'TEST${'${Random().nextInt(10000)}'.padLeft(4, '0')}1', visa: 'VISA00030');

/// What the last digit of a test passport makes a check of it find.
const List<({String ends, String found})> testPassports = [
  (ends: '1 to 4', found: 'nothing'),
  (ends: '5', found: 'somebody under 18'),
  (ends: '6', found: 'somebody who holds a public office'),
  (ends: '7', found: 'a passport that was reported lost'),
  (ends: '8', found: 'somebody on a sanctions list'),
  (ends: '9', found: 'no answer'),
  (ends: '0', found: 'no such passport'),
];

final _address = RegExp(r'^[^\s@]+@(?:[a-z0-9-]+\.)*(?:example\.(?:com|net|org)|[a-z0-9-]+\.(?:example|test))$', caseSensitive: false);
final _passport = RegExp(r'^TEST\d{5}$');
final _visa = RegExp(r'^VISA\d{5}$');

String? _read(String typed, RegExp shape) {
  final number = typed.replaceAll(RegExp(r'[\s-]'), '').toUpperCase();
  return shape.hasMatch(number) ? number : null;
}
