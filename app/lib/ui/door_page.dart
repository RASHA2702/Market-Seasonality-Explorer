import 'package:flutter/services.dart';
import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'code_page.dart';
import 'form_parts.dart';
import 'frame.dart';
import 'heading.dart';
import 'words.dart';

/// What an address and a password are asked for.
enum Door { signUp, signIn, freeze }

/// Asks for an address and a password: from somebody new, from somebody with a wallet, or from somebody who has to freeze theirs from here.
class DoorPage extends StatefulWidget {
  const DoorPage({required this.model, required this.door, this.address = '', super.key});

  static Future<void> open(BuildContext context, WalletModel model, Door door) => Navigator.push(
    context,
    MaterialPageRoute<void>(
      builder: (_) => DoorPage(model: model, door: door),
    ),
  );

  final WalletModel model;
  final Door door;

  /// What was typed elsewhere already.
  final String address;

  @override
  State<DoorPage> createState() => _DoorPageState();
}

class _DoorPageState extends State<DoorPage> {
  late final _address = TextEditingController(text: widget.address);
  final _password = TextEditingController();
  bool _passwordIsShown = false;
  bool _sending = false;
  String? _wrongAddress;
  String? _wrongPassword;
  String? _wrong;

  bool get _isNew => widget.door == Door.signUp;

  @override
  void dispose() {
    _address.dispose();
    _password.dispose();
    super.dispose();
  }

  Future<void> _send() async {
    if (_sending) {
      return;
    }
    final (address, password) = (_address.text.trim(), _password.text);
    final wrongAddress = sayAddress(address);
    final wrongPassword = _isNew ? sayNewPassword(password) : sayPassword(password);
    setState(() {
      _wrongAddress = wrongAddress;
      _wrongPassword = wrongPassword;
      _wrong = null;
      _sending = wrongAddress == null && wrongPassword == null;
    });
    if (!_sending) {
      return;
    }

    String? wrong;
    CodeSent? sent;
    final ask = _isNew ? widget.model.signUp : widget.model.signIn;
    try {
      if (widget.door == Door.freeze) {
        await widget.model.freezeWithoutSigningIn(address, password);
      } else {
        sent = await ask(address, password);
      }
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (!mounted) {
      return;
    }

    setState(() {
      _sending = false;
      _wrong = wrong;
    });
    if (sent != null) {
      await Navigator.push(
        context,
        MaterialPageRoute<void>(
          builder: (_) => CodePage(model: widget.model, sent: sent!, isNew: _isNew, again: () => ask(address, password)),
        ),
      );
    } else if (wrong == null) {
      leave(context); // the page behind says that the wallet is frozen
    }
  }

  @override
  Widget build(BuildContext context) => Frame(
    field: _What(widget.door),
    // So that a browser or a phone keeps address and password together, and can offer them.
    page: AutofillGroup(
      child: FormBox(
        children: [
          TextField(
            controller: _address,
            enabled: !_sending,
            autofocus: Frame.isWide(context) && widget.address.isEmpty,
            keyboardType: TextInputType.emailAddress,
            textInputAction: TextInputAction.next,
            autocorrect: false,
            enableSuggestions: false,
            autofillHints: const [AutofillHints.email],
            inputFormatters: [LengthLimitingTextInputFormatter(254)],
            decoration: InputDecoration(
              labelText: 'Email address',
              helperText: _isNew ? 'Make one up that ends in @example.com.' : null,
              errorText: _wrongAddress,
            ),
            onChanged: (_) => setState(() => _wrongAddress = null),
          ),
          const SizedBox(height: 20),
          TextField(
            controller: _password,
            enabled: !_sending,
            obscureText: !_passwordIsShown,
            textInputAction: TextInputAction.done,
            autocorrect: false,
            enableSuggestions: false,
            autofillHints: [_isNew ? AutofillHints.newPassword : AutofillHints.password],
            inputFormatters: [LengthLimitingTextInputFormatter(128)],
            decoration: InputDecoration(
              labelText: 'Password',
              helperText: _isNew ? '12 characters or more, and not one you use anywhere else.' : null,
              errorText: _wrongPassword,
              suffixIcon: TextButton(
                onPressed: () => setState(() => _passwordIsShown = !_passwordIsShown),
                child: Text(
                  _passwordIsShown ? 'Hide' : 'Show',
                  semanticsLabel: _passwordIsShown ? 'Hide the password' : 'Show the password',
                ),
              ),
            ),
            onChanged: (_) => setState(() => _wrongPassword = null),
            onSubmitted: (_) => _send(),
          ),
          const SizedBox(height: 24),
          if (_wrong case final wrong?) ...[Wrong(wrong), const SizedBox(height: 16)],
          FilledButton(
            onPressed: _sending ? null : _send,
            child: Text(switch (widget.door) {
              Door.freeze => _sending ? 'Freezing…' : 'Freeze my wallet',
              _ => _sending ? 'Sending…' : 'Send me a code',
            }, textAlign: TextAlign.center),
          ),
          const SizedBox(height: 8),
          TextButton(onPressed: () => leave(context), child: const Text('Back')),
        ],
      ),
    ),
  );
}

class _What extends StatelessWidget {
  const _What(this.door);

  final Door door;

  @override
  Widget build(BuildContext context) {
    final (heading, explained) = switch (door) {
      Door.signUp => ('Sign up', 'We mail a code to your address. Your wallet opens with it, so nobody else can open one in your name.'),
      Door.signIn => ('Sign in', 'After this we mail a code to your address, so nobody gets in who only knows your password.'),
      Door.freeze => (
        'Freeze your wallet',
        'No money goes in or out from then on, and everybody who is signed in is signed out. You can unfreeze it once you sign in again.',
      ),
    };
    return PageHead(heading, explained);
  }
}
