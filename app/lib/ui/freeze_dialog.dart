import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import '../data/wallet_model.dart';
import 'form_parts.dart';
import 'words.dart';

/// Asks whether to freeze the wallet, and does it. That signs out here too, so the page at the start then closes this.
Future<void> askToFreeze(BuildContext context, WalletModel model) => showDialog<void>(
  // Whoever asks may stand on the indigo, where letters are white. The question does not.
  context: Navigator.of(context).context,
  builder: (_) => _FreezeDialog(model),
);

class _FreezeDialog extends StatefulWidget {
  const _FreezeDialog(this.model);

  final WalletModel model;

  @override
  State<_FreezeDialog> createState() => _FreezeDialogState();
}

class _FreezeDialogState extends State<_FreezeDialog> {
  bool _freezing = false;
  String? _wrong;

  Future<void> _freeze() async {
    setState(() {
      _freezing = true;
      _wrong = null;
    });
    String? wrong;
    try {
      await widget.model.freeze();
    } on WalletProblem catch (problem) {
      wrong = sayProblem(problem);
    }
    if (mounted) {
      setState(() {
        _freezing = false;
        _wrong = wrong;
      });
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('Freeze this wallet?'),
    content: SingleChildScrollView(
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        mainAxisSize: MainAxisSize.min,
        children: [
          const Text('No money can go in or out, and everybody is signed out, here too. You can unfreeze it once you sign in again.'),
          if (_wrong case final wrong?) ...[const SizedBox(height: 16), Wrong(wrong)],
        ],
      ),
    ),
    actions: [
      TextButton(onPressed: () => leave(context), child: const Text('Leave it open')),
      TextButton(onPressed: _freezing ? null : _freeze, child: Text(_freezing ? 'Freezing…' : 'Freeze it')),
    ],
  );
}
