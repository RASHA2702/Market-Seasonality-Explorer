import 'dart:math';

import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/ui/look.dart';

/// How much lighter one colour is than the other, from 1 to 21, as the web's accessibility rules count it.
double contrast(Color a, Color b) {
  final (lighter, darker) = (max(a.computeLuminance(), b.computeLuminance()), min(a.computeLuminance(), b.computeLuminance()));
  return (lighter + 0.05) / (darker + 0.05);
}

void main() {
  for (final brightness in Brightness.values) {
    test('Everything that is written can be read, ${brightness.name}', () {
      final theme = walletTheme(brightness);
      final colors = theme.colorScheme;
      final look = theme.extension<Look>()!;
      final typed = theme.inputDecorationTheme.fillColor!;
      final sheet = theme.bottomSheetTheme.backgroundColor!;
      final written = {
        'on the page': (colors.onSurface, colors.surface),
        'beside the point': (look.muted, colors.surface),
        'beside the point on a sheet': (look.muted, sheet),
        'money that came in': (look.moneyIn, colors.surface),
        'what is wrong': (colors.error, colors.surface),
        'what is wrong on a sheet': (colors.error, sheet),
        'an amount being typed': (colors.onSurface, typed),
        'a label in the field': (look.muted, typed),
        'on a button': (colors.onPrimary, colors.primary),
        'a button without a face': (colors.primary, colors.surface),
        'a button without a face in a question': (colors.primary, theme.dialogTheme.backgroundColor!),
        'a question': (theme.dialogTheme.titleTextStyle!.color!, theme.dialogTheme.backgroundColor!),
        'what a question is about': (theme.dialogTheme.contentTextStyle!.color!, theme.dialogTheme.backgroundColor!),
        'what the mail says': (colors.onSurface, colors.surfaceContainerLow),
        'on the indigo': (look.onField, look.field),
        'on a button on the indigo': (look.field, look.onField),
        'on a button there that waits': (look.field, look.print),
        'that the money is not real': (look.onStrip, look.strip),
        'a message at the foot': (colors.onInverseSurface, colors.inverseSurface),
      };
      written.forEach(
        (what, pair) => expect(contrast(pair.$1, pair.$2), greaterThanOrEqualTo(what.contains('waits') ? 3 : 4.5), reason: what),
      );

      // What shows where the keyboard is, and where a field or button ends.
      for (final (edge, behind) in [
        (look.strip, look.field),
        (colors.outline, colors.surface),
        (colors.outline, sheet),
        (look.print, look.field),
      ]) {
        expect(contrast(edge, behind), greaterThanOrEqualTo(3));
      }
    });
  }
}
