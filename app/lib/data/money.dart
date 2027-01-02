/// An amount of money: a whole number of the smallest unit of its currency (paise for rupees), so that nothing is lost to rounding.
final class Money implements Comparable<Money> {
  const Money(this.asset, this.units, {this.decimals = 2}) : assert(units >= 0), assert(decimals >= 0);

  /// Reads an amount as the gateway writes it, for example `4519.50`.
  factory Money.fromGateway(String asset, String amount) {
    final parts = _gatewayAmount.firstMatch(amount);
    if (parts == null) {
      throw FormatException('Not an amount', amount);
    }
    final fraction = parts.group(2) ?? '';
    return Money(asset, int.parse('${parts.group(1)}$fraction'), decimals: fraction.length);
  }

  /// Reads an amount as it stands in an answer of the gateway: `{"asset": "INR", "amount": "4519.50"}`.
  factory Money.read(Object? answer) {
    final fields = answer! as Map<String, dynamic>;
    return Money.fromGateway(fields['asset'] as String, fields['amount'] as String);
  }

  /// Reads what a person typed: `1500`, `₹1,500.5` or `1,50,000`. Null for anything that could be meant in two ways, such as `12,50`.
  static Money? tryRead(String text, {required Money like}) {
    final typed = text.trim().replaceFirst(RegExp(r'^₹\s*'), '');
    final parts = (_plain.firstMatch(typed) ?? _grouped.firstMatch(typed));
    final fraction = parts?.group(2) ?? '';
    if (parts == null || fraction.length > like.decimals) {
      return null;
    }
    final whole = parts.group(1)!.replaceAll(',', '');
    return Money(like.asset, int.parse('${whole.isEmpty ? '0' : whole}${fraction.padRight(like.decimals, '0')}'), decimals: like.decimals);
  }

  static final _gatewayAmount = RegExp(r'^(\d{1,13})(?:\.(\d{1,4}))?$');
  static final _plain = RegExp(r'^(?=.*\d)(\d{0,12})(?:\.(\d*))?$');

  /// Groups of three as in most countries, or as in India: three digits last, and two in each group before them.
  static final _grouped = RegExp(r'^(\d{1,3}(?:,\d{3}){1,3}|\d{1,2}(?:,\d{2}){1,4},\d{3})(?:\.(\d*))?$');

  static const rupee = 'INR';

  final String asset;
  final int units;
  final int decimals;

  bool get isZero => units == 0;

  Money operator +(Money other) => Money(asset, units + _same(other).units, decimals: decimals);

  Money operator -(Money other) => Money(asset, units - _same(other).units, decimals: decimals);

  /// The same currency's amount of this many whole units: `like.whole(500)` for ₹500.00.
  Money whole(int amount) => Money(asset, amount * _unit, decimals: decimals);

  /// As the gateway reads it.
  String toGateway() => _fixed('$_wholePart');

  /// As a person reads it: `₹1,50,000.00`, or `USD 150,000.00` for a currency this app has no sign for.
  @override
  String toString() => asset == rupee ? '₹${_fixed(_group('$_wholePart', 2))}' : '$asset ${_fixed(_group('$_wholePart', 3))}';

  /// What stands in front of the field where somebody types an amount: the sign of the currency, or its name if this app has none for it.
  String get sign => asset == rupee ? '₹' : asset;

  /// Without the paise if there are none: `₹500` rather than `₹500.00`.
  String get short => decimals > 0 && units % _unit == 0 ? '$this'.substring(0, '$this'.length - decimals - 1) : '$this';

  /// India counts in lakhs, so ₹1,50,000 is what most visitors would write as 150,000. Said from one lakh on, where the two differ.
  String? get inOtherCountries =>
      asset == rupee && _wholePart >= 100000 ? '${_group('$_wholePart', 2)} is how India writes ${_group('$_wholePart', 3)}.' : null;

  @override
  int compareTo(Money other) => units.compareTo(_same(other).units);

  bool operator >(Money other) => compareTo(other) > 0;

  @override
  bool operator ==(Object other) => other is Money && other.asset == asset && other.units == units && other.decimals == decimals;

  @override
  int get hashCode => Object.hash(asset, units, decimals);

  int get _unit {
    var unit = 1;
    for (var i = 0; i < decimals; i++) {
      unit *= 10;
    }
    return unit;
  }

  int get _wholePart => units ~/ _unit;

  String _fixed(String whole) => decimals == 0 ? whole : '$whole.${'${units % _unit}'.padLeft(decimals, '0')}';

  Money _same(Money other) =>
      other.asset == asset && other.decimals == decimals ? other : throw ArgumentError.value(other, 'other', 'is not in $asset');

  /// The last three digits, and before them groups of [size].
  static String _group(String digits, int size) {
    if (digits.length <= 3) {
      return digits;
    }
    final groups = [digits.substring(digits.length - 3)];
    for (var end = digits.length - 3; end > 0; end -= size) {
      groups.insert(0, digits.substring(end > size ? end - size : 0, end));
    }
    return groups.join(',');
  }
}
