import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'heading.dart';
import 'hem.dart';
import 'keyboard_focus.dart';
import 'look.dart';
import 'money_sheet.dart';
import 'movement_list.dart';
import 'words.dart';

/// The whole app so far: a way to open a wallet, and then what is in it and where it went.
class WalletPage extends StatefulWidget {
  const WalletPage({required this.model, required this.now, super.key});

  final WalletModel model;
  final DateTime Function() now;

  @override
  State<WalletPage> createState() => _WalletPageState();
}

class _WalletPageState extends State<WalletPage> {
  late final AppLifecycleListener _lifecycle;

  /// Whether the sheet is open in which money is added or paid.
  bool _asking = false;

  @override
  void initState() {
    super.initState();
    _lifecycle = AppLifecycleListener(onResume: widget.model.refresh);
  }

  @override
  void dispose() {
    _lifecycle.dispose();
    super.dispose();
  }

  Future<void> _ask({required bool paying}) async {
    setState(() => _asking = true);
    await showMoneySheet(context, widget.model, paying: paying);
    if (mounted) {
      setState(() => _asking = false);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    body: ListenableBuilder(
      listenable: widget.model,
      builder: (context, _) => LayoutBuilder(
        builder: (context, room) {
          final wide = room.maxWidth >= 840;
          return Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              _TestMoneyStrip(margin: wide ? 40 : 20),
              Expanded(child: wide ? _twoColumns(context) : _oneColumn(context)),
            ],
          );
        },
      ),
    ),
  );

  Widget _oneColumn(BuildContext context) {
    final list = ListView(
      padding: EdgeInsets.zero,
      physics: const AlwaysScrollableScrollPhysics(),
      children: [
        ColoredBox(
          color: Look.of(context).field,
          child: Padding(padding: const EdgeInsets.fromLTRB(20, 24, 20, 20), child: _field(context)),
        ),
        const Hem.below(),
        Padding(padding: const EdgeInsets.fromLTRB(20, 16, 20, 32), child: _page(context)),
      ],
    );
    return widget.model.wallet == null ? list : RefreshIndicator(onRefresh: widget.model.refresh, child: list);
  }

  Widget _twoColumns(BuildContext context) => Row(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      SizedBox(
        width: 420,
        child: ColoredBox(
          color: Look.of(context).field,
          child: SingleChildScrollView(padding: const EdgeInsets.fromLTRB(40, 48, 32, 40), child: _field(context)),
        ),
      ),
      const Hem.beside(),
      Expanded(
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(40, 44, 40, 40),
          child: Align(
            alignment: AlignmentDirectional.topStart,
            child: ConstrainedBox(constraints: const BoxConstraints(maxWidth: 620), child: _page(context)),
          ),
        ),
      ),
    ],
  );

  /// What lies on the indigo: what there is, and what can be done with it.
  Widget _field(BuildContext context) {
    final look = Look.of(context);
    final text = Theme.of(context).textTheme.apply(bodyColor: look.onField, displayColor: look.onField);
    final wallet = widget.model.wallet;
    if (wallet == null) {
      return _Welcome(model: widget.model, text: text);
    }

    // What was asked for last may be missing here. Whoever sees no trace of a payment would make it again, so first it is looked for.
    final unsure = widget.model.behind && !_asking;
    Widget button(String label, {required bool paying, bool second = false}) => _FieldButton(
      label: unsure && widget.model.busy && !second ? 'Checking your wallet…' : label,
      second: second,
      onPressed: unsure ? null : () => _ask(paying: paying),
    );
    final explained = wallet.balance.inOtherCountries;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        // One thing for a screen reader: the heading and the balance under it.
        Semantics(
          container: true,
          header: true,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text('In your wallet', style: text.bodyLarge),
              const SizedBox(height: 4),
              FittedBox(
                fit: BoxFit.scaleDown,
                child: Text('${wallet.balance}', maxLines: 1, style: text.displayLarge?.copyWith(fontFeatures: evenDigits)),
              ),
              if (explained != null) Text(explained, style: text.bodyMedium),
            ],
          ),
        ),
        const SizedBox(height: 24),
        // With nothing in it there is only one thing to do.
        if (wallet.balance.isZero)
          button('Add test money', paying: false)
        else ...[
          button('Pay a test shop', paying: true),
          const SizedBox(height: 12),
          button('Add test money', paying: false, second: true),
        ],
      ],
    );
  }

  Widget _page(BuildContext context) {
    final model = widget.model;
    final wallet = model.wallet;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (model.problem != null) _Problem(retry: wallet == null ? model.open : model.refresh),
        if (wallet == null)
          const _AboutTheTrial()
        else ...[
          MovementList(movements: model.movements, now: widget.now(), fresh: model.fresh),
          if (model.hasEarlier)
            Align(
              alignment: AlignmentDirectional.centerStart,
              child: TextButton(onPressed: model.busy ? null : model.showEarlier, child: const Text('Show earlier movements')),
            ),
          const SizedBox(height: 32),
          _Foot(model: model, wallet: wallet),
        ],
      ],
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

class _Welcome extends StatelessWidget {
  const _Welcome({required this.model, required this.text});

  final WalletModel model;
  final TextTheme text;

  @override
  Widget build(BuildContext context) => Column(
    crossAxisAlignment: CrossAxisAlignment.stretch,
    children: [
      Heading(model.ended ? 'This test wallet is closed' : 'Rupees for your trip to India', style: text.headlineMedium),
      const SizedBox(height: 12),
      Text(
        model.ended
            ? 'The server does not know this app any more. That happens after 30 days, or when a test server is started again.'
            : 'Open a test wallet, add made-up money and pay made-up shops with it.',
        style: text.bodyLarge,
      ),
      const SizedBox(height: 28),
      _FieldButton(
        label: model.busy
            ? 'Opening…'
            : model.ended
            ? 'Open a new test wallet'
            : 'Open a test wallet',
        onPressed: model.busy ? null : model.open,
      ),
    ],
  );
}

class _AboutTheTrial extends StatelessWidget {
  const _AboutTheTrial();

  static const _facts = [
    'The money is made up, and so are the shops.',
    'Nobody asks for your name, a card or a passport.',
    'Closing the app closes the wallet, and nobody can open it again.',
  ];

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Heading('This is a trial', style: text.titleLarge),
        for (final fact in _facts)
          Padding(
            padding: const EdgeInsets.only(top: 8),
            child: Text(fact, style: text.bodyLarge),
          ),
      ],
    );
  }
}

class _FieldButton extends StatelessWidget {
  const _FieldButton({required this.label, required this.onPressed, this.second = false});

  final String label;
  final VoidCallback? onPressed;

  /// Whether another button above it is what most people are here for.
  final bool second;

  @override
  Widget build(BuildContext context) {
    final look = Look.of(context);
    final words = Text(label, textAlign: TextAlign.center);
    if (second) {
      final theme = Theme.of(context).outlinedButtonTheme.style!;
      return OutlinedButton(
        onPressed: onPressed,
        style: OutlinedButton.styleFrom(foregroundColor: look.onField, disabledForegroundColor: look.print).copyWith(
          side: WidgetStateProperty.resolveWith(
            (states) => states.contains(WidgetState.focused) && KeyboardFocus.isShown
                ? theme.side?.resolve(states)
                : BorderSide(color: look.print, width: 1.5),
          ),
        ),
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

class _Problem extends StatelessWidget {
  const _Problem({required this.retry});

  final VoidCallback retry;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    return Padding(
      padding: const EdgeInsets.only(bottom: 24),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Semantics(
            container: true, // so that only this is read out, not what follows as well
            liveRegion: true,
            child: Text(noAnswer, style: theme.textTheme.titleMedium?.copyWith(color: theme.colorScheme.error)),
          ),
          const SizedBox(height: 12),
          OutlinedButton(onPressed: retry, child: const Text('Try again')),
        ],
      ),
    );
  }
}

class _Foot extends StatelessWidget {
  const _Foot({required this.model, required this.wallet});

  final WalletModel model;
  final Wallet wallet;

  Future<void> _close(BuildContext context) async {
    final sure = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Close this test wallet?'),
        content: const Text('Nobody can open it again, and the test money in it stays there.'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Keep it')),
          TextButton(onPressed: () => Navigator.pop(context, true), child: const Text('Close wallet')),
        ],
      ),
    );
    if (sure ?? false) {
      await model.close();
    }
  }

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          'This wallet belongs to ${wallet.holder}. It is open only until you close the app.',
          style: text.bodyMedium?.copyWith(color: Look.of(context).muted),
        ),
        const SizedBox(height: 4),
        // Their words begin where the text above them does.
        Transform.translate(
          offset: const Offset(-Look.linkRoom, 0),
          child: Wrap(
            spacing: 8,
            children: [
              TextButton(onPressed: () => _close(context), child: const Text('Close this test wallet')),
              TextButton(
                onPressed: () => showLicensePage(context: context, applicationName: 'Test wallet'),
                child: const Text('Licences'),
              ),
            ],
          ),
        ),
      ],
    );
  }
}
