import 'package:material_ui/material_ui.dart';

import '../data/card_money.dart';
import '../data/wallet_model.dart';
import 'bank_code_page.dart';
import 'form_parts.dart';
import 'heading.dart';
import 'words.dart';

/// What is between the wallet and somebody's cards, or did not get from one to the other. Usually there is nothing.
class CardNews extends StatelessWidget {
  const CardNews({required this.model, super.key});

  final WalletModel model;

  @override
  Widget build(BuildContext context) {
    final sentBack = model.wallet!.sentBack;
    // Something can come of these by itself, without anybody doing anything here.
    final moves = sentBack.isNotEmpty || model.topUps.any((topUp) => _movesByItself(topUp.status));
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        for (final topUp in model.topUps) _aboutTopUp(context, topUp),
        for (final part in sentBack)
          _News(
            line: '${part.returned} is on its way back',
            more: '${sayCard(part.card)} gets it for ${part.amount} from your wallet. That can take a few minutes.',
          ),
        if (moves)
          Padding(
            padding: const EdgeInsets.only(bottom: 32),
            child: Align(
              alignment: AlignmentDirectional.centerStart,
              child: OutlinedButton(onPressed: model.busy ? null : model.refresh, child: Text(model.busy ? 'Checking…' : 'Check again')),
            ),
          ),
      ],
    );
  }

  static bool _movesByItself(TopUpStatus status) => status == TopUpStatus.underWay || status == TopUpStatus.returning;

  Widget _aboutTopUp(BuildContext context, TopUp topUp) {
    final said = sayTopUp(topUp, until: topUp.answerBy == null ? '' : sayTime(context, topUp.answerBy!));
    return _News(
      line: said.line,
      more: said.more,
      button: topUp.status == TopUpStatus.awaitingCode
          ? _button('Enter the code', () => BankCodePage.open(context, model, topUp))
          : topUp.status.cameToNothing
          ? _button('Hide this', () => model.hasRead(topUp))
          : null,
    );
  }

  /// It has a key, so that the keyboard is not at the one that comes in its place: whoever came back from entering the code would hide what became
  /// of it by pressing Enter once more.
  static Widget _button(String label, VoidCallback onPressed) =>
      OutlinedButton(key: ValueKey(label), onPressed: onPressed, child: Text(label));
}

class _News extends StatelessWidget {
  const _News({required this.line, required this.more, this.button});

  final String line;
  final String more;
  final Widget? button;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    return Padding(
      padding: const EdgeInsets.only(bottom: 32),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Heading(line, style: text.titleLarge),
          const SizedBox(height: 8),
          Text(more, style: text.bodyLarge),
          if (button case final button?) ...[const SizedBox(height: 12), button],
        ],
      ),
    );
  }
}
