import 'package:material_ui/material_ui.dart';

import '../data/wallet_model.dart';
import 'door_page.dart';
import 'field_button.dart';
import 'heading.dart';

/// What somebody sees who is not signed in: what this is, or why they no longer are, and the two ways in.
class Welcome extends StatelessWidget {
  const Welcome({required this.model, super.key});

  final WalletModel model;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    final (heading, explained) = switch (model.signedOut) {
      null => ('Rupees for your trip to India', 'Sign up as somebody you make up, add money with a test card and pay test shops with it.'),
      SignedOut.over => (
        'You were signed out',
        'That happens when nobody has used the app for a while, and when a wallet is frozen. What is in your wallet is still there.',
      ),
      SignedOut.frozen => ('Your wallet is frozen', 'No money can go in or out, and everybody was signed out. Sign in to unfreeze it.'),
    };
    // Whoever was here before has a wallet already.
    final isNew = model.signedOut == null;
    final ways = [
      for (final door in isNew ? const [Door.signUp, Door.signIn] : const [Door.signIn, Door.signUp])
        FieldButton(
          label: door == Door.signUp ? 'Sign up' : 'Sign in',
          second: door == (isNew ? Door.signIn : Door.signUp),
          onPressed: () => DoorPage.open(context, model, door),
        ),
    ];
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Heading(heading, style: text.headlineMedium),
        const SizedBox(height: 12),
        Text(explained, style: text.bodyLarge),
        const SizedBox(height: 28),
        ways.first,
        const SizedBox(height: 12),
        ways.last,
      ],
    );
  }
}

/// What there is to know before signing in, and what to do about a phone that is gone.
class BeforeSigningIn extends StatelessWidget {
  const BeforeSigningIn({required this.model, super.key});

  static const _facts = [
    'The money is made up, and so are the cards and the shops.',
    'Make up the address and the passport too. Real ones are not taken.',
    'Closing the app signs you out. Your wallet stays, and you can sign in to it again.',
  ];

  final WalletModel model;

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
        if (model.signedOut != SignedOut.frozen) ...[
          const SizedBox(height: 32),
          Heading('Is your phone gone?', style: text.titleLarge),
          const SizedBox(height: 8),
          Text('Freeze your wallet from here. Your address and your password are enough.', style: text.bodyLarge),
          const SizedBox(height: 12),
          OutlinedButton(onPressed: () => DoorPage.open(context, model, Door.freeze), child: const Text('Freeze my wallet')),
        ],
      ],
    );
  }
}
