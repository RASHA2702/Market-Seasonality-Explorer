import 'package:material_ui/material_ui.dart';

import 'hem.dart';
import 'look.dart';

/// What every page of the app is drawn on: a strip that says the money is not real, what counts on a field of indigo, and the rest below its
/// hem or, where there is room, beside it.
class Frame extends StatelessWidget {
  const Frame({required this.field, required this.page, this.onRefresh, super.key});

  final Widget field;
  final Widget page;

  /// What pulling the page down does, if anything.
  final Future<void> Function()? onRefresh;

  /// Whether there is room for the page beside the field.
  static bool isWide(BuildContext context) => MediaQuery.sizeOf(context).width >= 840;

  @override
  Widget build(BuildContext context) {
    final wide = isWide(context);
    return Scaffold(
      body: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          _TestMoneyStrip(margin: wide ? 40 : 20),
          Expanded(child: wide ? _twoColumns(context) : _oneColumn(context)),
        ],
      ),
    );
  }

  Widget _oneColumn(BuildContext context) {
    // Not a list: that forgets what is scrolled out of sight, and with it what somebody has typed there.
    final column = SingleChildScrollView(
      physics: const AlwaysScrollableScrollPhysics(),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          ColoredBox(
            color: Look.of(context).field,
            child: Padding(
              padding: const EdgeInsets.fromLTRB(20, 24, 20, 20),
              child: _OnField(child: field),
            ),
          ),
          const Hem.below(),
          Padding(padding: const EdgeInsets.fromLTRB(20, 16, 20, 32), child: page),
        ],
      ),
    );
    return onRefresh == null ? column : RefreshIndicator(onRefresh: onRefresh!, child: column);
  }

  /// Each is a group of its own, so that the Tab key goes through all of the field and then all of the page, not back and forth by height.
  Widget _twoColumns(BuildContext context) => Row(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      FocusTraversalGroup(
        child: SizedBox(
          width: 420,
          child: ColoredBox(
            color: Look.of(context).field,
            child: SingleChildScrollView(
              padding: const EdgeInsets.fromLTRB(40, 48, 32, 40),
              child: _OnField(child: field),
            ),
          ),
        ),
      ),
      const Hem.beside(),
      Expanded(
        child: FocusTraversalGroup(
          child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(40, 44, 40, 40),
            child: Align(
              alignment: AlignmentDirectional.topStart,
              child: ConstrainedBox(constraints: const BoxConstraints(maxWidth: 620), child: page),
            ),
          ),
        ),
      ),
    ],
  );
}

/// Has what is written on the indigo, and the buttons without a face there, in the colour that can be read on it.
class _OnField extends StatelessWidget {
  const _OnField({required this.child});

  final Widget child;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final ink = Look.of(context).onField;
    return Theme(
      data: theme.copyWith(
        textTheme: theme.textTheme.apply(bodyColor: ink, displayColor: ink),
        textButtonTheme: TextButtonThemeData(style: theme.textButtonTheme.style!.copyWith(foregroundColor: WidgetStatePropertyAll(ink))),
      ),
      child: child,
    );
  }
}

/// Always in view, whatever else is.
class _TestMoneyStrip extends StatelessWidget {
  const _TestMoneyStrip({required this.margin});

  /// What lies below it begins as far from the edge.
  final double margin;

  @override
  Widget build(BuildContext context) {
    final look = Look.of(context);
    return ColoredBox(
      color: look.strip,
      child: SafeArea(
        bottom: false,
        child: Padding(
          padding: EdgeInsets.symmetric(horizontal: margin, vertical: 8),
          child: Text(
            'Test money only. Nothing here is real.',
            style: Theme.of(context).textTheme.titleMedium?.copyWith(color: look.onStrip),
          ),
        ),
      ),
    );
  }
}
