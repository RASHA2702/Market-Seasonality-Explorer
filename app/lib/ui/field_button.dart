import 'package:material_ui/material_ui.dart';

import 'look.dart';

/// A button on the indigo.
class FieldButton extends StatelessWidget {
  const FieldButton({required this.label, required this.onPressed, this.second = false, super.key});

  final String label;
  final VoidCallback? onPressed;

  /// Whether another button above it is what most people are here for.
  final bool second;

  @override
  Widget build(BuildContext context) {
    final look = Look.of(context);
    final words = Text(label, textAlign: TextAlign.center);
    if (second) {
      return OutlinedButton(
        onPressed: onPressed,
        style: OutlinedButton.styleFrom(
          foregroundColor: look.onField,
          disabledForegroundColor: look.print,
        ).copyWith(side: look.edge(always: look.print)),
        child: words,
      );
    }
    return FilledButton(
      onPressed: onPressed,
      style: FilledButton.styleFrom(
        backgroundColor: look.onField,
        foregroundColor: look.field,
        disabledBackgroundColor: look.print,
        disabledForegroundColor: look.field,
      ),
      child: words,
    );
  }
}
