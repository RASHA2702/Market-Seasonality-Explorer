import 'dart:math';

import 'package:flutter/services.dart';

import 'card_money.dart';

/// What stands on a card. It is kept for as long as it takes to send it, and written nowhere.
final class CardDetails {
  const CardDetails({required this.number, required this.month, required this.year, required this.securityCode});

  /// Digits only.
  final String number;
  final int month;
  final int year;
  final String securityCode;
}

/// The number that was typed, if it is that of one of these cards. This app is for trying a wallet out, so a number that could be on a real
/// card is refused here, before it is sent anywhere. The gateway's sandbox does so too.
String? readTestCard(String typed, List<TestCard> cards) {
  final number = _digits(typed);
  return cards.any((card) => card.number == number) ? number : null;
}

/// The month and the year until which a card can be used: `04/29` or `04/2029`. Null if it is no such date.
({int month, int year})? readExpiry(String typed) {
  final parts = RegExp(r'^(0[1-9]|1[0-2])/(\d{2}|\d{4})$').firstMatch(writeExpiry(typed));
  if (parts == null) {
    return null;
  }
  final year = int.parse(parts.group(2)!);
  return (month: int.parse(parts.group(1)!), year: year < 100 ? 2000 + year : year);
}

/// A number as it stands on a card: `4000 0082 6000 0000`.
String writeCardNumber(String typed) {
  final digits = _digits(typed);
  return [for (var i = 0; i < digits.length; i += 4) digits.substring(i, min(i + 4, digits.length))].join(' ');
}

/// A date as it stands on a card, as far as it was typed: `0429` is `04/29`. A month of one digit gets its zero as soon as it can be no other:
/// after `4`, but after `1` only with a stroke.
String writeExpiry(String typed) {
  final digits = _digits(typed);
  final all = typed.startsWith(RegExp(r'\s*(?:[2-9]|\d\s*/)')) ? '0$digits' : digits;
  return all.length <= 2 ? all : '${all.substring(0, 2)}/${all.substring(2)}';
}

String _digits(String text) => text.replaceAll(_other, '');

final _other = RegExp(r'\D');

/// Writes what somebody types the way it stands on a card, and leaves the cursor where it was among the digits.
class AsOnACard extends TextInputFormatter {
  const AsOnACard.number() : _write = writeCardNumber, _most = 19;

  const AsOnACard.expiry() : _write = writeExpiry, _most = 6;

  final String Function(String typed) _write;

  /// No more digits than this fit.
  final int _most;

  @override
  TextEditingValue formatEditUpdate(TextEditingValue oldValue, TextEditingValue newValue) {
    final text = _write(newValue.text);
    if (_digits(text).length > _most) {
      return oldValue;
    }

    var at = text.length;
    if (newValue.selection.isValid) {
      for (var after = _digits(newValue.selection.textAfter(newValue.text)).length; after > 0; at--) {
        if (!text.startsWith(_other, at - 1)) {
          after--;
        }
      }
    }
    // In front of what stands between the digits, so that Backspace gets past it. The Delete key does not move the cursor, and has to leave it
    // behind that to get any further.
    if (newValue.selection.start != oldValue.selection.start && at > 0 && text.startsWith(_other, at - 1)) {
      at--;
    }
    return TextEditingValue(
      text: text,
      selection: TextSelection.collapsed(offset: at),
    );
  }
}
