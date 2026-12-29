import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'field_button.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'freeze_dialog.dart';
import 'heading.dart';
import 'look.dart';
import 'money_sheet.dart';
import 'movement_list.dart';
import 'papers_page.dart';
import 'welcome.dart';
import 'words.dart';

/// The page at the start: the ways into a wallet, and for whoever is signed in what is in theirs and where it went.
class WalletPage extends StatefulWidget {
  const WalletPage({required this.model, required this.now, super.key});

  final WalletModel model;
  final DateTime Function() now;

  @override
  State<WalletPage> createState() => _WalletPageState();
}

class _WalletPageState extends State<WalletPage> {
  late final AppLifecycleListener _lifecycle;
  bool _signedIn = false;

  /// Whether the sheet is open in which money is added or paid.
  bool _asking = false;

  @override
  void initState() {
    super.initState();
    _lifecycle = AppLifecycleListener(onResume: widget.model.refresh);
    widget.model.addListener(_closeWhatIsOver);
  }

  @override
  void dispose() {
    widget.model.removeListener(_closeWhatIsOver);
    _lifecycle.dispose();
    super.dispose();
  }

  /// What lies over this page is about signing in, or about the wallet of whoever was signed in. It is over when that changes.
  void _closeWhatIsOver() {
    final signedIn = widget.model.wallet != null;
    if (signedIn != _signedIn) {
      _signedIn = signedIn;
      Navigator.of(context).popUntil((route) => route.isFirst);
    }
  }

  Future<void> _ask({required bool paying}) async {
    setState(() => _asking = true);
    await showMoneySheet(context, widget.model, paying: paying);
    if (mounted) {
      setState(() => _asking = false);
    }
  }

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: widget.model,
    builder: (context, _) {
      final model = widget.model;
      final wallet = model.wallet;
      return wallet == null
          ? Frame(
              field: Welcome(model: model),
              page: BeforeSigningIn(model: model),
            )
          : Frame(
              field: _InTheWallet(model: model, wallet: wallet, now: widget.now(), asking: _asking, onAsk: _ask),
              page: _WhereItWent(model: model, wallet: wallet, now: widget.now()),
              onRefresh: model.refresh,
            );
    },
  );
}

/// What there is, and what can be done with it.
class _InTheWallet extends StatelessWidget {
  const _InTheWallet({required this.model, required this.wallet, required this.now, required this.asking, required this.onAsk});

  final WalletModel model;
  final Wallet wallet;
  final DateTime now;
  final bool asking;
  final void Function({required bool paying}) onAsk;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    final explained = wallet.balance.inOtherCountries;
    final hurdle = wallet.person.hurdle;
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
        if (hurdle != null) ...[
          const SizedBox(height: 16),
          Text(sayHurdle(hurdle, wallet.person, now: now), style: text.bodyLarge),
          const SizedBox(height: 20),
          _over(context, hurdle),
        ] else ...[
          const SizedBox(height: 24),
          ..._money(),
        ],
        const SizedBox(height: 12),
        // Their words begin where everything else does.
        Transform.translate(
          offset: const Offset(-Look.linkRoom, 0),
          child: Wrap(
            spacing: 8,
            children: [
              if (hurdle != Hurdle.frozen)
                TextButton(onPressed: () => askToFreeze(context, model), child: const Text('Freeze this wallet')),
              TextButton(onPressed: model.signOut, child: const Text('Sign out')),
            ],
          ),
        ),
      ],
    );
  }

  /// The button that takes whoever it is over the hurdle. Where only our staff can do that, it looks whether they have.
  Widget _over(BuildContext context, Hurdle hurdle) {
    if (hurdle.needsPapers) {
      return FieldButton(label: 'Enter passport and visa', onPressed: () => PapersPage.open(context, model));
    }
    return hurdle == Hurdle.frozen
        ? FieldButton(label: model.busy ? 'One moment…' : 'Unfreeze it', onPressed: model.busy ? null : model.unfreeze)
        : FieldButton(label: model.busy ? 'Checking…' : 'Check again', onPressed: model.busy ? null : model.refresh, second: true);
  }

  List<Widget> _money() {
    // What was asked for last may be missing here. Whoever sees no trace of a payment would make it again, so first it is looked for.
    final unsure = model.behind && !asking;
    Widget button(String label, {required bool paying, bool second = false}) => FieldButton(
      label: unsure && model.busy && !second ? 'Checking your wallet…' : label,
      second: second,
      onPressed: unsure ? null : () => onAsk(paying: paying),
    );
    return [
      // With nothing in it there is only one thing to do.
      if (wallet.balance.isZero)
        button('Add test money', paying: false)
      else ...[
        button('Pay a test shop', paying: true),
        const SizedBox(height: 12),
        button('Add test money', paying: false, second: true),
      ],
    ];
  }
}

/// The movements, and below them whose wallet this is.
class _WhereItWent extends StatelessWidget {
  const _WhereItWent({required this.model, required this.wallet, required this.now});

  final WalletModel model;
  final Wallet wallet;
  final DateTime now;

  @override
  Widget build(BuildContext context) {
    final person = wallet.person;
    final text = Theme.of(context).textTheme;
    final aside = text.bodyMedium?.copyWith(color: Look.of(context).muted);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (model.problem case final problem?) _Problem(sayProblem(problem), retry: model.refresh),
        if (person.hurdle == Hurdle.underReview) ...[
          Heading('Who our staff are', style: text.titleLarge),
          const SizedBox(height: 8),
          Text(
            'In this trial, whoever runs the server plays them. They find you on its page /review, under “People with wallets”.',
            style: text.bodyLarge,
          ),
          const SizedBox(height: 32),
        ],
        if (model.movements case final movements?)
          MovementList(movements: movements, now: now, fresh: model.fresh)
        else if (model.busy)
          Text('Looking up where your money went…', style: aside),
        if (model.hasEarlier)
          Align(
            alignment: AlignmentDirectional.centerStart,
            child: TextButton(onPressed: model.busy ? null : model.showEarlier, child: const Text('Show earlier movements')),
          ),
        const SizedBox(height: 32),
        Text(
          person.name == null
              ? 'You are signed in as ${person.email}.'
              : 'This is the wallet of ${person.name}. You are signed in as ${person.email}.',
          style: aside,
        ),
        if (person.visaUntil case final until? when person.hurdle == null)
          Text('Your visa ends on ${sayDate(until, now: now)}. Until then, money can go in and out.', style: aside),
        const SizedBox(height: 4),
        // Its words begin where the text above them does.
        Transform.translate(
          offset: const Offset(-Look.linkRoom, 0),
          child: Align(
            alignment: AlignmentDirectional.centerStart,
            child: TextButton(
              onPressed: () => showLicensePage(context: context, applicationName: 'Test wallet'),
              child: const Text('Licences'),
            ),
          ),
        ),
      ],
    );
  }
}

class _Problem extends StatelessWidget {
  const _Problem(this.said, {required this.retry});

  final String said;
  final VoidCallback retry;

  @override
  Widget build(BuildContext context) => Padding(
    padding: const EdgeInsets.only(bottom: 24),
    child: Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Wrong(said),
        const SizedBox(height: 12),
        OutlinedButton(onPressed: retry, child: const Text('Try again')),
      ],
    ),
  );
}
