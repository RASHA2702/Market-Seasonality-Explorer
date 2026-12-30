import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/data/wallet_model.dart';

import 'pretend_cards.dart';

/// Somebody who is new to the gateway.
const noor = 'noor@example.com';
const noorsPassword = 'two mangoes before noon';

/// Stands in for the gateway: it keeps wallets and whoever they belong to by the same rules, and can be told to say no or to get lost.
///
/// It knows Maya, whose passport and visa staff have seen, so her money can go in and out.
class PretendGateway {
  PretendGateway({this.pageSize = 50});

  static const _codeLasts = Duration(minutes: 10);

  final int pageSize;
  final List<http.Request> asked = [];
  late final PretendCards cards = PretendCards(this);
  final KeptWallet maya = KeptWallet('maya@example.com', 'a long walk in Goa')
    ..status = 'Approved'
    ..passport = 'XXXX0001'
    ..visa = 'XXXX0030'
    ..name = 'Anna Testperson'
    ..visaUntil = '2027-01-27';
  late final Map<String, KeptWallet> _people = {maya.email: maya};
  final Map<String, KeptWallet> _signedIn = {};
  final Map<String, ({String email, String? newPassword, String? code})> _tickets = {};
  int _mails = 0;
  int _tokens = 0;
  DateTime now = DateTime.utc(2026, 12, 28, 9, 2);
  Money most = const Money(Money.rupee, 20000000);

  /// Whoever does nothing for so long is signed out.
  Duration idle = const Duration(minutes: 30);

  /// Answers this once instead of doing what is asked.
  http.Response? answerOnceWith;

  /// A fault of the app itself while it asks, once.
  Error? faultOnce;

  /// Whether nobody answers at all.
  bool offline = false;

  /// After this many more answers nobody answers any more.
  int? answersLeft;

  /// Whether the next request is done and its answer lost on the way.
  bool loseNextAnswer = false;

  /// The next request is done, and its answer comes when this is completed.
  Completer<void>? holdNextAnswer;

  late final WalletApi api = WalletApi(Uri.parse('https://gateway.example/'), MockClient(_answer));
  late final WalletModel model = WalletModel(api);

  /// The code in the latest mail.
  String get code => '${482900 + _mails}';

  Iterable<http.Request> asksFor(String method, String path) =>
      asked.where((request) => request.method == method && request.url.path == path);

  KeptWallet? whoHas(String email) => _people[email];

  /// Maya signs in as far as [model] is concerned. What was asked for that does not count.
  Future<void> letMayaIn() async {
    await model.enterCode(await model.signIn(maya.email, maya.password), code);
    asked.clear();
  }

  /// Maya signs in as far as [api] is concerned: this is her token. What was asked for that does not count.
  Future<String> tokenForMaya() async {
    final sent = await api.signIn(maya.email, maya.password);
    final (:token, idle: _, wallet: _) = await api.enterCode(sent.ticket, code);
    asked.clear();
    return token;
  }

  /// As when Maya's money is spent, added or sent back from somewhere else.
  void moveElsewhere(int units, {String description = 'Visa ····0000', String? kind}) => maya.move(units, description, now, kind: kind);

  /// As when nobody has used the wallet for a while, or staff froze it.
  void signEverybodyOut() => _signedIn.clear();

  /// As when the gateway was started again, and kept nothing.
  void forgetEverybody() {
    _people.clear();
    _signedIn.clear();
    _tickets.clear();
  }

  Future<http.Response> _answer(http.Request request) async {
    asked.add(request);
    if (faultOnce case final fault?) {
      faultOnce = null;
      throw fault;
    }
    if (answersLeft case final left?) {
      offline = left <= 0;
      answersLeft = left - 1;
    }
    if (offline) {
      throw http.ClientException('No route to host', request.url);
    }
    if (answerOnceWith case final answer?) {
      answerOnceWith = null;
      return answer;
    }

    final answer = _do(request);
    if (holdNextAnswer case final held?) {
      holdNextAnswer = null;
      await held.future;
    }
    if (loseNextAnswer) {
      loseNextAnswer = false;
      throw http.ClientException('Connection closed before full header was received', request.url);
    }
    return answer;
  }

  http.Response _do(http.Request request) {
    final what = '${request.method} ${request.url.path}';
    final sent = request.body.isEmpty ? const <String, Object?>{} : jsonDecode(request.body) as Map<String, Object?>;
    switch (what) {
      case 'POST /v1/wallet/sign-up':
        final password = sent['password']! as String;
        return password.length < 12 ? refusal('PASSWORD_NOT_ALLOWED') : _mail(sent['email']! as String, newPassword: password);
      case 'POST /v1/wallet/sign-in':
        return _knows(sent) == null ? refusal('SIGN_IN_FAILED', 401) : _mail(sent['email']! as String);
      case 'POST /v1/wallet/emergency-freeze':
        final kept = _knows(sent);
        return kept == null ? refusal('SIGN_IN_FAILED', 401) : _freeze(kept);
      case 'POST /v1/wallet/session':
        return _enter(sent['ticket']! as String, sent['code']! as String);
    }

    final kept = _signedIn[request.headers['Authorization']?.replaceFirst('Bearer ', '')];
    if (kept == null) {
      return http.Response('', 401);
    }

    if (cards.answer(request, kept, sent) case final answer?) {
      return answer;
    }

    switch (what) {
      case 'GET /v1/wallet':
        return json(_wallet(kept));
      case 'GET /v1/wallet/movements':
        final before = int.parse(request.url.queryParameters['before'] ?? '1000000');
        final found = kept.movements.reversed.where((movement) => movement['number']! as int < before);
        final shown = found.take(pageSize).toList();
        return json({'movements': shown, 'next': found.length > shown.length ? shown.last['number'] : null});
      case 'DELETE /v1/wallet/session':
        _signedIn.remove(request.headers['Authorization']!.replaceFirst('Bearer ', ''));
        return http.Response('', 204);
      case 'POST /v1/wallet/freeze':
        return _freeze(kept);
      case 'POST /v1/wallet/unfreeze':
        kept.frozenByYouAt = null;
        return json(_person(kept));
      case 'POST /v1/wallet/papers':
        return _papers(kept, passport: sent['passportNumber']! as String, visa: sent['visaNumber']! as String);
      case 'POST /v1/sandbox/wallet/payments':
        return _pay(kept, request.headers['Idempotency-Key'], shop: sent['shop']! as String, amount: sent['amount']! as String);
      default:
        return http.Response('', 404);
    }
  }

  KeptWallet? _knows(Map<String, Object?> sent) {
    final kept = _people[(sent['email']! as String).toLowerCase()];
    return kept?.password == sent['password'] ? kept : null;
  }

  http.Response _mail(String typed, {String? newPassword}) {
    final email = typed.toLowerCase();
    final knownAlready = newPassword != null && _people.containsKey(email);
    _mails++;
    _tickets['ticket $_mails'] = (email: email, newPassword: newPassword, code: knownAlready ? null : code);
    return json({
      'ticket': 'ticket $_mails',
      'sentTo': email,
      'expiresAt': now.add(_codeLasts).toUtc().toIso8601String(),
      'testMail': {
        'to': email,
        'subject': knownAlready
            ? 'You already have a wallet'
            : newPassword == null
            ? 'Your code to sign in to your wallet'
            : 'Your code to open a wallet',
        'text': knownAlready ? 'Sign in to it instead.' : 'Your code is $code. It works for 10 minutes.\n\nGive this code to nobody.',
      },
    });
  }

  http.Response _enter(String ticket, String code) {
    final sent = _tickets[ticket];
    if (sent == null) {
      return refusal('CODE_NO_LONGER_WORKS');
    }
    if (sent.code != code) {
      return refusal('CODE_NOT_VALID');
    }
    _tickets.remove(ticket);
    final token = 'token ${++_tokens}'; // never one that opened something before
    final kept = _people[sent.email] ??= KeptWallet(sent.email, sent.newPassword!);
    _signedIn[token] = kept;
    return json({
      'token': token,
      'expiresAt': now.add(const Duration(hours: 12)).toUtc().toIso8601String(),
      'idleMinutes': idle.inMinutes,
      'wallet': _wallet(kept),
    }, 201);
  }

  http.Response _freeze(KeptWallet kept) {
    kept.frozenByYouAt ??= now;
    _signedIn.removeWhere((_, whose) => whose == kept);
    return http.Response('', 204);
  }

  http.Response _papers(KeptWallet kept, {required String passport, required String visa}) {
    if (kept.status == 'UnderReview') {
      return refusal('PAPERS_UNDER_REVIEW');
    }
    if (kept.status == 'Approved') {
      return refusal('PAPERS_ALREADY_APPROVED');
    }
    if (passport.endsWith('5')) {
      return refusal('UNDER_AGE');
    }
    kept
      ..status = 'UnderReview'
      ..passport = 'XXXX${passport.substring(5)}'
      ..visa = 'XXXX${visa.substring(5)}'
      ..papersSentAt = now
      ..name = null
      ..visaUntil = null;
    return json(_person(kept));
  }

  http.Response _pay(KeptWallet kept, String? key, {required String shop, required String amount}) {
    if (key == null) {
      return refusal('IDEMPOTENCY_KEY_REQUIRED');
    }
    if (kept.byKey[key] case final made?) {
      return json(made, 201);
    }
    if (kept.whyMoneyStands case final why?) {
      return refusal(why);
    }
    final money = Money.fromGateway(Money.rupee, amount);
    if (money > kept.balance) {
      return refusal('NOT_ENOUGH_MONEY');
    }
    return json(kept.byKey[key] = kept.move(-money.units, shop, now), 201);
  }

  Map<String, Object?> _wallet(KeptWallet kept) => {
    'walletId': '7d3c1f4e-0000-4000-8000-000000000001',
    'openedAt': '2026-12-28T09:00:00Z',
    'balances': [
      {'asset': kept.balance.asset, 'amount': kept.balance.toGateway()},
    ],
    'mostItMayHold': {'asset': most.asset, 'amount': most.toGateway()},
    'person': _person(kept),
    'cardMoney': cards.news(kept),
  };

  static Map<String, Object?> _person(KeptWallet kept) => {
    'email': kept.email,
    'status': kept.status,
    'passport': kept.passport,
    'visa': kept.visa,
    'papersSentAt': kept.papersSentAt?.toUtc().toIso8601String(),
    'name': kept.name,
    'visaUntil': kept.visaUntil,
    'frozenByYouAt': kept.frozenByYouAt?.toUtc().toIso8601String(),
    'frozenByUsAt': kept.frozenByUsAt?.toUtc().toIso8601String(),
  };

  static http.Response json(Object body, [int status = 200]) =>
      http.Response.bytes(utf8.encode(jsonEncode(body)), status, headers: const {'content-type': 'application/json; charset=utf-8'});

  static http.Response refusal(String code, [int status = 422]) => json({
    'error': {'code': code, 'message': 'What a developer reads.'},
  }, status);
}

/// A wallet and whoever it belongs to, as the pretend gateway keeps them. A test changes them as staff would, or somebody elsewhere.
class KeptWallet {
  KeptWallet(this.email, this.password);

  final String email;
  final String password;
  final List<Map<String, Object?>> movements = [];
  final Map<String, Map<String, Object?>> byKey = {};
  final List<KeptTopUp> topUps = [];
  final List<Map<String, Object?>> sentBack = [];
  KeptOfferBack? offeredBack;
  Money balance = const Money(Money.rupee, 0);
  String status = 'NoPapers';
  String? passport;
  String? visa;
  DateTime? papersSentAt;
  String? name;
  String? visaUntil;
  DateTime? frozenByYouAt;
  DateTime? frozenByUsAt;

  bool get _isFrozen => frozenByUsAt != null || frozenByYouAt != null;

  /// Why nobody can add money or pay with it now; null if they can.
  String? get whyMoneyStands => _isFrozen
      ? 'WALLET_FROZEN'
      : status == 'Approved'
      ? null
      : status == 'VisaOver'
      ? 'VISA_OVER'
      : 'PAPERS_NOT_APPROVED';

  /// Why nothing can go back to a card now; null if it can.
  String? get whyNothingGoesBack => _isFrozen
      ? 'WALLET_FROZEN'
      : status == 'NotAccepted'
      ? 'PAPERS_NOT_APPROVED'
      : null;

  Map<String, Object?> move(int units, String description, DateTime at, {String? kind}) {
    balance = Money(balance.asset, balance.units + units);
    final made = {
      'movementId': '7d3c1f4e-0000-4000-9000-${'${movements.length + 1}'.padLeft(12, '0')}',
      'number': movements.length + 1,
      'kind': kind ?? (units > 0 ? 'MoneyAdded' : 'Payment'),
      'asset': balance.asset,
      'amount': Money(balance.asset, units.abs()).toGateway(),
      'balanceAfter': balance.toGateway(),
      'description': description,
      'at': at.toUtc().toIso8601String(),
    };
    movements.add(made);
    return made;
  }
}
