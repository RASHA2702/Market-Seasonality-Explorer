import 'dart:async';
import 'dart:math';

import 'package:flutter/foundation.dart';

import 'card_details.dart';
import 'card_money.dart';
import 'money.dart';
import 'wallet_api.dart';

/// A shop to pay. It has one key for as long as it is asked for, so the shop is paid once however often this is sent.
final class Payment {
  Payment(this.shop, this.amount);

  final String shop;
  final Money amount;
  final String key = _newKey();

  static String _newKey() {
    final random = Random.secure();
    return [for (var i = 0; i < 16; i++) random.nextInt(256).toRadixString(16).padLeft(2, '0')].join();
  }
}

/// Why nobody is signed in any more, although somebody was.
enum SignedOut {
  /// The gateway does not know this app any more, or nobody has used it for a while.
  over,

  /// The wallet was frozen from here, which signs everybody out.
  frozen,
}

/// The wallet of whoever is signed in, if anybody is, and what they can do with it.
///
/// What opens the wallet is kept in memory only, so closing the app signs out. That leaves nothing behind on a computer that somebody else
/// uses.
class WalletModel extends ChangeNotifier {
  WalletModel(this._api);

  final WalletApi _api;
  String? _token;
  Duration? _idle;
  int? _next;
  bool _disposed = false;

  /// What has been asked for and is not done yet, one after another: what is read after a payment then always has the payment in it.
  Future<void> _turns = Future.value();
  int _waiting = 0;

  /// Every try to move money, from when it is sent until the wallet was read after its end. Until then the wallet may lack it.
  final Set<Completer<void>> _tries = {};

  Wallet? _wallet;
  List<Movement>? _movements;
  TopUpTerms? _terms;
  WalletProblem? _problem;
  SignedOut? _signedOut;
  Set<int> _fresh = const {};

  /// The number of the last movement before what was done last from here, until the wallet was read after that.
  int? _doneAfter;

  /// The payments by card that came to nothing, as far as somebody has read that here.
  final Set<String> _known = {};

  /// Null while nobody is signed in.
  Wallet? get wallet => _wallet;

  /// The latest first. Null until they were read.
  List<Movement>? get movements => _movements;

  /// Whether there are movements before the ones in [movements].
  bool get hasEarlier => _next != null;

  /// What there is to know before adding money. Null until it was read, together with the movements.
  TopUpTerms? get terms => _terms;

  /// Payments by card that somebody has to be told about: the ones that have not ended, and the last one if it came to nothing and they have not
  /// read that here.
  List<TopUp> get topUps => [
    for (final topUp in _wallet?.topUps ?? const <TopUp>[])
      if (!_known.contains(topUp.id)) topUp,
  ];

  /// What went wrong when the wallet was last read. What goes wrong with anything else goes to who asked for it.
  WalletProblem? get problem => _problem;

  bool get busy => _waiting > 0;

  /// Whether something was asked for here that may be missing in [wallet]: from when it is sent until the wallet is read after it. Nothing
  /// else should be asked for in between, or a person who sees no trace of a payment makes it a second time.
  bool get behind => _tries.isNotEmpty;

  /// After how long without anybody here to sign out. The gateway does so too when it was asked nothing for as long. Null while nobody is
  /// signed in.
  Duration? get idle => _idle;

  /// Why nobody is signed in any more. Null if nobody was, or they signed out themselves.
  SignedOut? get signedOut => _signedOut;

  /// The numbers of the movements that came with what was done last from here, to point them out once.
  Set<int> get fresh => _fresh;

  /// Asks for a wallet for somebody new. They get a code, and [enterCode] opens the wallet with it. Throws a [WalletProblem], like
  /// everything below that says nothing else.
  Future<CodeSent> signUp(String email, String password) => _api.signUp(email, password);

  /// Asks for the code to sign in with.
  Future<CodeSent> signIn(String email, String password) => _api.signIn(email, password);

  /// Signs in with the code that was sent, and reads the wallet.
  Future<void> enterCode(CodeSent sent, String code) async {
    final opened = await _api.enterCode(sent.ticket, code);
    _forget();
    _token = opened.token;
    _idle = opened.idle;
    _wallet = opened.wallet;
    _signedOut = null;
    await refresh();
  }

  /// Freezes the wallet of somebody who is not signed in here.
  Future<void> freezeWithoutSigningIn(String email, String password) async {
    await _api.freezeWithoutSigningIn(email, password);
    _signedOut = SignedOut.frozen;
    _tell();
  }

  /// Reads the wallet and the latest movements again. What goes wrong is in [problem].
  Future<void> refresh() => _inTurn(_read);

  /// Adds the movements before the ones in [movements]. What goes wrong is in [problem].
  Future<void> showEarlier() => _inTurn(() async {
    final next = _next;
    late final MovementPage page;
    if (next != null && await _asHolder((token) async => page = await _api.movements(token, before: next))) {
      _movements = [...?_movements, ...page.movements];
      _next = page.next;
    }
  });

  /// Has a passport and a visa checked, and reads the wallet again whatever came of it: when no answer came, that says whether they arrived.
  Future<void> sendPapers({required String passport, required String visa}) async {
    try {
      await _asHolder((token) => _api.sendPapers(token, passport: passport, visa: visa));
    } finally {
      await refresh();
    }
  }

  /// Freezes the wallet. That signs everybody out, here too.
  Future<void> freeze() async {
    try {
      if (await _asHolder(_api.freeze)) {
        _forget();
        _signedOut = SignedOut.frozen;
        _tell();
      }
    } on NoAnswer {
      await refresh(); // if it was done after all, nobody is signed in here any more
      rethrow;
    }
  }

  /// Lifts the freeze, and reads the wallet again whatever came of it. What goes wrong is in [problem].
  Future<void> unfreeze() => _inTurn(() async {
    try {
      await _asHolder(_api.unfreeze);
    } finally {
      await _read();
    }
  });

  /// Pays a shop. Like everything below that can move money, this reads the wallet again afterwards. When it throws, it did not happen, or may
  /// not have happened.
  Future<void> pay(Payment payment) => _move((token) => _api.pay(token, payment.shop, payment.amount, key: payment.key));

  /// Asks what it costs to add this with a card in this currency.
  Future<TopUp> offerTopUp(Money amount, String currency) => _ask((token) => _api.offerTopUp(token, amount, currency));

  /// Has a card pay for what was offered. Whatever comes of it is in the answer, also that the bank said no.
  Future<TopUp> payByCard(TopUp offer, CardDetails card) => _move((token) => _api.payByCard(token, offer.id, card));

  /// Sends the code that the bank of the card wants.
  Future<TopUp> enterBankCode(TopUp topUp, String code) => _move((token) => _api.enterBankCode(token, topUp.id, code));

  /// Looks how far a payment by card has got.
  Future<TopUp> lookAgain(TopUp topUp) => _move((token) => _api.topUp(token, topUp.id));

  /// Says that somebody has read here what came of a payment by card, so that they are not told again.
  void hasRead(TopUp topUp) {
    if (topUp.status.cameToNothing) {
      _known.add(topUp.id);
      _tell();
    }
  }

  /// Asks what the cards get when all that is left goes back to them.
  Future<SendBack> offerSendBack() => _ask(_api.offerSendBack);

  /// Sends back what was offered.
  Future<SendBack> sendBack(SendBack offer) => _move((token) => _api.sendBack(token, offer.id));

  /// Signs out. The gateway is told, so that what opened the wallet opens nothing any more; if it cannot be told, the app forgets it all the
  /// same. [away] says that nobody asked for this, but that nobody was here any more.
  Future<void> signOut({bool away = false}) async {
    final token = _token;
    if (token == null) {
      return;
    }

    _forget();
    _problem = null;
    _signedOut = away ? SignedOut.over : null;
    _tell();
    try {
      await _api.endSession(token);
    } on WalletProblem {
      // Nobody has the token now.
    }
  }

  /// Asks for something that can move money, and reads the wallet after it.
  Future<T> _move<T>(Future<T> Function(String token) ask) async {
    if (_token == null) {
      throw const SessionOver();
    }

    final before = _movements;
    final tried = Completer<void>();
    _tries.add(tried);
    _turns = Future.wait([_turns, tried.future]); // what is asked for from now on is read after it
    _tell();
    final T answer;
    try {
      answer = await _ask(ask);
    } on Refused {
      _tries.remove(tried); // it did nothing
      _tell();
      rethrow;
    } finally {
      tried.complete();
    }

    if (before != null) {
      _doneAfter = before.firstOrNull?.number ?? 0;
    }
    await refresh();
    return answer;
  }

  Future<void> _read() async {
    final ended = _tries.where((tried) => tried.isCompleted).toList();
    final doneAfter = _doneAfter;
    late final Wallet wallet;
    late final MovementPage page;
    late final TopUpTerms terms;
    final read = await _asHolder((token) async {
      await Future.wait([
        _api.wallet(token).then((read) => wallet = read),
        _api.movements(token).then((read) => page = read),
        _api.topUpTerms(token).then((read) => terms = read),
      ]);
    });
    if (read) {
      _wallet = wallet;
      _movements = page.movements;
      _next = page.next;
      _terms = terms;
      _tries.removeAll(ended);
      if (doneAfter != null) {
        _doneAfter = null;
        _fresh = {
          for (final movement in page.movements)
            if (movement.number > doneAfter) movement.number,
        };
      }
    }
  }

  /// Asks the gateway something as whoever is signed in, and gives them the answer. If nobody is, or they signed out before it came, their session
  /// is over.
  Future<T> _ask<T>(Future<T> Function(String token) ask) async {
    late final T answer;
    if (!await _asHolder((token) async => answer = await ask(token))) {
      throw const SessionOver();
    }
    return answer;
  }

  /// Asks the gateway something about the wallet of whoever is signed in. False if nobody is, or if they signed out before the answer came.
  Future<bool> _asHolder(Future<void> Function(String token) ask) async {
    final token = _token;
    if (token == null) {
      return false;
    }

    try {
      await ask(token);
    } on SessionOver {
      if (token == _token) {
        _forget();
        _signedOut = SignedOut.over;
        _tell();
      }
      rethrow;
    }
    return token == _token;
  }

  Future<void> _inTurn(Future<void> Function() work) {
    _waiting++;
    _problem = null;
    _tell();
    final turn = _turns.then((_) async {
      try {
        await work();
      } on SessionOver {
        // The screen says so: see [signedOut].
      } on WalletProblem catch (problem) {
        _problem = problem;
      } finally {
        _waiting--;
        _tell();
      }
    });
    _turns = turn.then((_) {}, onError: (_) {}); // a fault in one does not stop what comes after it
    return turn;
  }

  void _forget() {
    _token = null;
    _idle = null;
    _wallet = null;
    _movements = null;
    _next = null;
    _terms = null;
    _fresh = const {};
    _doneAfter = null;
    _tries.clear();
  }

  void _tell() {
    if (!_disposed) {
      notifyListeners();
    }
  }

  @override
  void dispose() {
    _disposed = true;
    super.dispose();
  }
}
