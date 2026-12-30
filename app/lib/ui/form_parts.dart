import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import 'look.dart';

/// Closes the page or the sheet that [context] is in, unless it was closed already.
void leave(BuildContext context, [Object? result]) {
  if (ModalRoute.isCurrentOf(context) ?? false) {
    Navigator.pop(context, result);
  }
}

/// Closes everything that lies over the wallet, unless [context] is not in what lies on top of it any more.
void leaveForTheWallet(BuildContext context) {
  if (ModalRoute.isCurrentOf(context) ?? false) {
    Navigator.popUntil(context, (route) => route.isFirst);
  }
}

/// Says at the foot of the page that something is done.
void sayDone(ScaffoldMessengerState messages, String done) {
  final small = MediaQuery.sizeOf(messages.context).width < 720;
  messages
    ..hideCurrentSnackBar()
    ..showSnackBar(SnackBar(content: Text(done), width: small ? null : 460));
}

/// The time of day until which something waits, as the device writes it.
String sayTime(BuildContext context, DateTime at) =>
    MaterialLocalizations.of(context)
        .formatTimeOfDay(TimeOfDay.fromDateTime(at.toLocal()), alwaysUse24HourFormat: MediaQuery.alwaysUse24HourFormatOf(context));

/// Lets a browser forget what it keeps of a field that it may fill in by itself. It then ends all typing, on whichever page. So this has to be done
/// before another page has a field open, and not as late as [AutofillGroup] does it: when the page of the field is thrown away.
void forgetWhatWasTyped() => TextInput.finishAutofillContext(shouldSave: false);

/// What somebody fills in: one thing under the other, and no wider than it has to be.
class FormBox extends StatelessWidget {
  const FormBox({required this.children, super.key});

  final List<Widget> children;

  @override
  Widget build(BuildContext context) => Align(
    alignment: AlignmentDirectional.topStart,
    child: ConstrainedBox(
      constraints: const BoxConstraints(maxWidth: 460),
      child: Column(crossAxisAlignment: CrossAxisAlignment.stretch, mainAxisSize: MainAxisSize.min, children: children),
    ),
  );
}

/// Says something new, where somebody looks who just pressed a button. A screen reader says it by itself.
class Notice extends StatelessWidget {
  const Notice(this.text, {this.style, super.key});

  final String text;
  final TextStyle? style;

  @override
  Widget build(BuildContext context) => Semantics(
    container: true, // so that only this is read out, not what follows as well
    liveRegion: true,
    child: Text(text, style: style ?? Theme.of(context).textTheme.bodyLarge),
  );
}

/// Says what went wrong.
class Wrong extends StatelessWidget {
  const Wrong(this.text, {super.key});

  final String text;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Notice(text, style: theme.textTheme.titleMedium?.copyWith(color: theme.colorScheme.error));
  }
}

/// Something and how much it is, on one line if both fit. A screen reader says them as one.
class AmountRow extends StatelessWidget {
  const AmountRow(this.what, this.amount, {this.style, super.key});

  final String what;
  final String amount;
  final TextStyle? style;

  @override
  Widget build(BuildContext context) {
    final style = this.style ?? Theme.of(context).textTheme.bodyLarge;
    return MergeSemantics(
      child: Padding(
        padding: const EdgeInsets.symmetric(vertical: 4),
        child: Wrap(
          alignment: WrapAlignment.spaceBetween,
          spacing: 16,
          children: [
            Text(what, style: style),
            Text(amount, style: style?.copyWith(fontFeatures: evenDigits)),
          ],
        ),
      ),
    );
  }
}
