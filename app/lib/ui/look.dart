import 'package:material_ui/material_ui.dart';

import 'keyboard_focus.dart';

/// The colours that are this app's own.
///
/// What a person has lies on a field of indigo, the dye that has its name from India, with a printed hem along its edge. Marigold is
/// kept for one thing: saying that the money is not real.
@immutable
final class Look extends ThemeExtension<Look> {
  const Look({
    required this.field,
    required this.onField,
    required this.print,
    required this.moneyIn,
    required this.muted,
    this.strip = const Color(0xFFF4B320),
    this.onStrip = const Color(0xFF1C1A3C),
  });

  static const light = Look(
    field: Color(0xFF2A2F78),
    onField: Color(0xFFFFFFFF),
    print: Color(0xFF7F86D2),
    moneyIn: Color(0xFF0B6A3B),
    muted: Color(0xFF575C80),
  );

  static const dark = Look(
    field: Color(0xFF343B92),
    onField: Color(0xFFFFFFFF),
    print: Color(0xFF8E95E4),
    moneyIn: Color(0xFF74D9A4),
    muted: Color(0xFFABB0D3),
  );

  static Look of(BuildContext context) => Theme.of(context).extension<Look>()!;

  /// What a button without a face has on either side of its words.
  static const double linkRoom = 12;

  final Color field;
  final Color onField;
  final Color print;
  final Color moneyIn;
  final Color muted;
  final Color strip;
  final Color onStrip;

  /// The edge of a button. Whoever moves around with the keyboard has to see where they are, so it is wide there, and otherwise of the colour that is
  /// [always] there.
  WidgetStateProperty<BorderSide?> edge({Color? always}) => WidgetStateProperty.resolveWith(
    (states) => states.contains(WidgetState.focused) && KeyboardFocus.isShown
        ? BorderSide(color: strip, width: 3)
        : always == null
        ? null
        : BorderSide(color: states.contains(WidgetState.disabled) ? always.withValues(alpha: 0.4) : always, width: 1.5),
  );

  @override
  Look copyWith() => this;

  @override
  Look lerp(Look? other, double t) => t < 0.5 ? this : other ?? this;
}

/// Digits of one width, so that amounts under each other line up.
const List<FontFeature> evenDigits = [FontFeature.tabularFigures()];

ThemeData walletTheme(Brightness brightness) {
  final dark = brightness == Brightness.dark;
  final look = dark ? Look.dark : Look.light;
  final ink = dark ? const Color(0xFFECEDFA) : const Color(0xFF1A1C3E);
  final page = dark ? const Color(0xFF12142C) : const Color(0xFFF5F6FC);
  final raised = dark ? const Color(0xFF1D2045) : const Color(0xFFFFFFFF);
  final accent = dark ? const Color(0xFFBCC2FF) : look.field;
  final colors = ColorScheme(
    brightness: brightness,
    primary: accent,
    onPrimary: dark ? const Color(0xFF1C2060) : const Color(0xFFFFFFFF),
    secondary: accent,
    onSecondary: dark ? const Color(0xFF1C2060) : const Color(0xFFFFFFFF),
    error: dark ? const Color(0xFFFFB4AB) : const Color(0xFFB3261E),
    onError: dark ? const Color(0xFF690005) : const Color(0xFFFFFFFF),
    surface: page,
    onSurface: ink,
    onSurfaceVariant: look.muted,
    surfaceContainerLow: raised,
    surfaceContainerHigh: raised,
    outline: dark ? const Color(0xFF7D83AD) : const Color(0xFF7B80A6),
    outlineVariant: dark ? const Color(0xFF3A3E6B) : const Color(0xFFD5D8EA),
    inverseSurface: ink,
    onInverseSurface: page,
  );

  TextStyle style(double size, double line, FontWeight weight) =>
      TextStyle(fontFamily: 'Anek Latin', fontSize: size, height: line / size, fontWeight: weight, color: ink);
  final text = TextTheme(
    displayLarge: style(56, 60, FontWeight.w600),
    headlineMedium: style(34, 38, FontWeight.w600),
    titleLarge: style(24, 30, FontWeight.w600),
    titleMedium: style(17, 24, FontWeight.w600),
    bodyLarge: style(17, 25, FontWeight.w400),
    bodyMedium: style(15, 22, FontWeight.w400),
    labelLarge: style(17, 24, FontWeight.w600),
  );

  const corners = RoundedRectangleBorder(borderRadius: BorderRadius.all(Radius.circular(8)));
  const size = Size(64, 52);
  // The letters of this font sit a little low in their line, so what is around them is a little higher.
  const room = EdgeInsets.fromLTRB(18, 11, 18, 13);

  return ThemeData(
    colorScheme: colors,
    scaffoldBackgroundColor: page,
    fontFamily: 'Anek Latin',
    textTheme: text,
    extensions: [look],
    filledButtonTheme: FilledButtonThemeData(
      style: FilledButton.styleFrom(
        minimumSize: size,
        padding: room,
        shape: corners,
        textStyle: text.labelLarge,
      ).copyWith(side: look.edge()),
    ),
    outlinedButtonTheme: OutlinedButtonThemeData(
      style: OutlinedButton.styleFrom(
        minimumSize: size,
        padding: room,
        shape: corners,
        textStyle: text.labelLarge,
      ).copyWith(side: look.edge(always: colors.outline)),
    ),
    textButtonTheme: TextButtonThemeData(
      style: TextButton.styleFrom(
        minimumSize: const Size(48, 48),
        padding: const EdgeInsets.fromLTRB(Look.linkRoom, 0, Look.linkRoom, 2),
        shape: corners,
        textStyle: text.titleMedium,
      ).copyWith(side: look.edge()),
    ),
    inputDecorationTheme: InputDecorationTheme(
      filled: true,
      fillColor: dark ? page : raised,
      border: const OutlineInputBorder(borderRadius: BorderRadius.all(Radius.circular(8))),
      labelStyle: text.bodyLarge?.copyWith(color: look.muted),
      helperStyle: text.bodyMedium?.copyWith(color: look.muted),
      errorStyle: text.bodyMedium?.copyWith(color: colors.error),
      floatingLabelBehavior: FloatingLabelBehavior.always, // inside, it is cut when letters are large
      helperMaxLines: 10,
      errorMaxLines: 10,
    ),
    bottomSheetTheme: BottomSheetThemeData(
      backgroundColor: raised,
      shape: const RoundedRectangleBorder(borderRadius: BorderRadius.vertical(top: Radius.circular(16))),
      constraints: const BoxConstraints(maxWidth: 520),
    ),
    dialogTheme: DialogThemeData(
      backgroundColor: raised,
      titleTextStyle: text.titleLarge,
      contentTextStyle: text.bodyLarge,
      shape: const RoundedRectangleBorder(borderRadius: BorderRadius.all(Radius.circular(16))),
    ),
    snackBarTheme: SnackBarThemeData(
      behavior: SnackBarBehavior.floating,
      shape: corners,
      contentTextStyle: text.titleMedium?.copyWith(color: page),
    ),
  );
}
