import 'package:material_ui/material_ui.dart';

/// Closes the page or the sheet that [context] is in, unless it was closed already.
void leave(BuildContext context, [Object? result]) {
  if (ModalRoute.isCurrentOf(context) ?? false) {
    Navigator.pop(context, result);
  }
}

/// What somebody fills in: one thing under the other, and no wider than it has to be.
class FormBox extends StatelessWidget {
  const FormBox({required this.children, super.key});

  final List<Widget> children;

  @override
  Widget build(BuildContext context) => Align(
    alignment: AlignmentDirectional.topStart,
    child: ConstrainedBox(
      constraints: const BoxConstraints(maxWidth: 460),
      child: AutofillGroup(
        child: Column(crossAxisAlignment: CrossAxisAlignment.stretch, mainAxisSize: MainAxisSize.min, children: children),
      ),
    ),
  );
}

/// Says what went wrong, where somebody looks who just pressed a button. A screen reader says it by itself.
class Wrong extends StatelessWidget {
  const Wrong(this.text, {super.key});

  final String text;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Semantics(
      container: true, // so that only this is read out, not what follows as well
      liveRegion: true,
      child: Text(text, style: theme.textTheme.titleMedium?.copyWith(color: theme.colorScheme.error)),
    );
  }
}
