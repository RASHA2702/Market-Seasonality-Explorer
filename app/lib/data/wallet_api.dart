import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

import 'card_details.dart';
import 'card_money.dart';
import 'money.dart';

/// What has to happen before somebody can add money or pay with it.
enum Hurdle {
  /// The gateway's staff froze it, and only they release it.
  frozenByStaff,

  /// Whoever it belongs to froze it.
  frozen,

  /// Nobody has seen a passport and a visa yet.
  noPapers,

  /// Staff look at the passport and the visa.
  underReview,

  /// Staff did not accept them, so there have to be others.
  notAccepted,

  /// The visa has ended. What is left can still go back to the cards it came from.
  visaOver;

  /// Whether the next step is to enter a passport and a visa.
  bool get needsPapers => this == noPapers || this == notAccepted || this == visaOver;

  /// Whether the money stands still altogether. With any other hurdle, what is there may still go back to the cards it came from.
  bool get isFrozen => this == frozenByStaff || this == frozen;
}

/// Whoever a wallet belongs to.
final class Person {
  const Person({required this.email, this.hurdle, this.passport, this.visa, this.name, this.visaUntil, this.frozenAt});

  final String email;

  /// Null when they can add money and pay with it.
  final Hurdle? hurdle;

  /// The last characters of the numbers that were entered last. There is no more of them.
  final String? passport;
  final String? visa;

  /// As it stands in the passport. Known once that was accepted, like [visaUntil].
  final String? name;

  /// The last day on which they may be in India: a day there, and no moment.
  final DateTime? visaUntil;

  /// Since when the wallet has been frozen, by whoever [hurdle] says.
  final DateTime? frozenAt;
}

/// What is in a wallet, whose it is, and the most it may hold.
final class Wallet {
  const Wallet({
    required this.person,
    required this.balance,
    required this.mostItMayHold,
    this.topUps = const [],
    this.sentBack = const [],
  });

  final Person person;
  final Money balance;
  final Money mostItMayHold;

  /// Payments by card that have not ended yet, and the last one if it came to nothing not long ago.
  final List<TopUp> topUps;

  /// What has left the wallet and is not on its card yet.
  final List<SentBack> sentBack;
}

/// What changed a balance: money was added, a shop was paid, or what was left went back to the card it came from.
enum MovementKind { added, paid, sentBack }

/// One change of the balance.
final class Movement {
  const Movement({required this.number, required this.kind, required this.amount, required this.description, required this.at});

  /// Counts the movements of a wallet from 1.
  final int number;
  final MovementKind kind;
  final Money amount;

  /// The shop, or the card.
  final String description;
  final DateTime at;
}

/// A code went to an address. The [ticket] belongs to it, and the two are sent back together.
///
/// The sandbox mails nothing. There the mail is here instead: [testMail].
final class CodeSent {
  const CodeSent({required this.ticket, required this.sentTo, required this.worksUntil, this.testMail});

  final String ticket;
  final String sentTo;
  final DateTime worksUntil;
  final ({String subject, String text})? testMail;
}

/// Somebody is signed in: [token] opens their wallet until nothing was asked with it for [idle].
typedef SignedIn = ({String token, Duration idle, Wallet wallet});

/// Part of the statement, the latest first. [next] is what to ask for to see the part after it; null at the end.
typedef MovementPage = ({List<Movement> movements, int? next});

/// Why something could not be done.
sealed class WalletProblem implements Exception {
  const WalletProblem();

  /// Whether the same can work a little later, without anybody doing anything about it.
  bool get mayPass => false;
}

/// The gateway said no, and why. This try did nothing.
final class Refused extends WalletProblem {
  const Refused(this.code);

  final String code;

  /// Whether one of the rules for money said no. They come after a look for the same request, so then an earlier try of it that got no answer
  /// was not done either. Any other no, such as for asking too often, says nothing about that.
  bool get settlesEarlierTries => const {
    'WALLET_FROZEN',
    'PAPERS_NOT_APPROVED',
    'VISA_OVER',
    'NOT_ENOUGH_MONEY',
    'WALLET_FULL',
    'MONTHLY_LIMIT',
    'OFFER_OVER',
    'NOT_FOUND',
    'INVALID_CARD_NUMBER',
    'INVALID_EXPIRY',
    'INVALID_SECURITY_CODE',
    'TEST_CARDS_ONLY',
    'CARD_COUNTRY_NOT_ACCEPTED',
    'TOP_UP_IN_PROGRESS',
    'TOO_MANY_CARD_TRIES',
  }.contains(code);

  /// Whether what somebody agreed to does not hold any more: its time is up, or something else was offered since.
  bool get isAboutTheOffer => code == 'OFFER_OVER' || code == 'NOT_FOUND';

  @override
  bool get mayPass => const {'PRICE_STALE', 'TOO_MANY_REQUESTS', 'WALLET_BUSY'}.contains(code);

  @override
  String toString() => 'Refused: $code';
}

/// No answer came, or none that can be understood. Whether anything happened is not known.
final class NoAnswer extends WalletProblem {
  const NoAnswer();

  @override
  bool get mayPass => true;
}

/// The gateway does not know this app any more, so the wallet cannot be used from here.
final class SessionOver extends WalletProblem {
  const SessionOver();
}

/// The gateway's part for wallets, as this app uses it. Every failure comes out as a [WalletProblem].
class WalletApi {
  WalletApi(this._server, this._http, {this.patience = const Duration(seconds: 20)});

  final Uri _server;
  final http.Client _http;

  /// How long to wait for an answer.
  final Duration patience;

  /// Asks for a wallet for somebody new. A code goes to their address, and there is no wallet before it comes back.
  Future<CodeSent> signUp(String email, String password) => _askForCode('v1/wallet/sign-up', email, password);

  /// Asks for the code that somebody with a wallet signs in with.
  Future<CodeSent> signIn(String email, String password) => _askForCode('v1/wallet/sign-in', email, password);

  Future<SignedIn> enterCode(String ticket, String code) async {
    final answer = await _send('POST', 'v1/wallet/session', body: {'ticket': ticket, 'code': code});
    return _read(
      () => (
        token: answer['token'] as String,
        idle: Duration(minutes: answer['idleMinutes'] as int),
        wallet: _wallet(answer['wallet'] as Map<String, dynamic>),
      ),
    );
  }

  /// Freezes the wallet of somebody who cannot sign in just now, because their phone is gone and their mail with it.
  Future<void> freezeWithoutSigningIn(String email, String password) =>
      _send('POST', 'v1/wallet/emergency-freeze', body: {'email': email, 'password': password});

  Future<Wallet> wallet(String token) async {
    final answer = await _send('GET', 'v1/wallet', token: token);
    return _read(() => _wallet(answer));
  }

  Future<MovementPage> movements(String token, {int? before}) async {
    final answer = await _send('GET', before == null ? 'v1/wallet/movements' : 'v1/wallet/movements?before=$before', token: token);
    return _read(
      () => (
        movements: [for (final movement in answer['movements'] as List<dynamic>) _movement(movement as Map<String, dynamic>)],
        next: answer['next'] as int?,
      ),
    );
  }

  /// Has a passport and a visa checked.
  Future<void> sendPapers(String token, {required String passport, required String visa}) =>
      _send('POST', 'v1/wallet/papers', token: token, body: {'passportNumber': passport, 'visaNumber': visa});

  /// No money goes in or out from now on, and nobody is signed in any more: the token opens nothing.
  Future<void> freeze(String token) => _send('POST', 'v1/wallet/freeze', token: token);

  /// Lifts the freeze that was the person's own.
  Future<void> unfreeze(String token) => _send('POST', 'v1/wallet/unfreeze', token: token);

  /// What somebody has to know before they add money.
  Future<TopUpTerms> topUpTerms(String token) async {
    final answer = await _send('GET', '$_topUps/terms', token: token);
    return _read(() => TopUpTerms.read(answer));
  }

  /// Asks what it costs to add this with a card in this currency. Nobody has agreed to anything then.
  Future<TopUp> offerTopUp(String token, Money amount, String currency) =>
      _topUp('POST', _topUps, token, {'amount': amount.toGateway(), 'currency': currency});

  /// Looks how far a payment by card has got.
  Future<TopUp> topUp(String token, String id) => _topUp('GET', '$_topUps/$id', token);

  /// Has a card pay for what was offered. Asked again, this says how far it has got, and nothing is charged twice.
  Future<TopUp> payByCard(String token, String id, CardDetails card) => _topUp('POST', '$_topUps/$id/card', token, {
    'number': card.number,
    'expiryMonth': card.month,
    'expiryYear': card.year,
    'securityCode': card.securityCode,
  });

  /// Sends the code that the bank wants. If it is wrong and can be tried again, the bank still waits for it afterwards.
  Future<TopUp> enterBankCode(String token, String id, String code) => _topUp('POST', '$_topUps/$id/code', token, {'code': code});

  /// Asks what each card gets when all that is left goes back. Nobody has agreed to anything then.
  Future<SendBack> offerSendBack(String token) => _sendBack(_sendBacks, token);

  /// Sends back what was offered. Asked again, this says how far it has got, and nothing is sent twice.
  Future<SendBack> sendBack(String token, String id) => _sendBack('$_sendBacks/$id/confirm', token);

  /// Pays a test shop. Asked again with the same [key], nothing happens twice.
  Future<Movement> pay(String token, String shop, Money amount, {required String key}) async {
    final body = {'shop': shop, 'amount': amount.toGateway()};
    final answer = await _send('POST', 'v1/sandbox/wallet/payments', token: token, key: key, body: body);
    return _read(() => _movement(answer));
  }

  /// From now on the token opens nothing.
  Future<void> endSession(String token) => _send('DELETE', 'v1/wallet/session', token: token);

  Future<CodeSent> _askForCode(String path, String email, String password) async {
    final answer = await _send('POST', path, body: {'email': email, 'password': password});
    return _read(
      () => CodeSent(
        ticket: answer['ticket'] as String,
        sentTo: answer['sentTo'] as String,
        worksUntil: DateTime.parse(answer['expiresAt'] as String),
        testMail: switch (answer['testMail']) {
          {'subject': final String subject, 'text': final String text} => (subject: subject, text: text),
          _ => null,
        },
      ),
    );
  }

  static const _topUps = 'v1/wallet/top-ups';
  static const _sendBacks = 'v1/wallet/send-backs';

  Future<TopUp> _topUp(String method, String path, String token, [Map<String, Object>? body]) async {
    final answer = await _send(method, path, token: token, body: body);
    return _read(() => TopUp.read(answer));
  }

  Future<SendBack> _sendBack(String path, String token) async {
    final answer = await _send('POST', path, token: token);
    return _read(() => SendBack.read(answer));
  }

  Future<Map<String, dynamic>> _send(String method, String path, {String? token, String? key, Map<String, Object>? body}) async {
    final request = http.Request(method, _server.resolve(path));
    if (token != null) {
      request.headers['Authorization'] = 'Bearer $token';
    }
    if (key != null) {
      request.headers['Idempotency-Key'] = key;
    }
    if (body != null) {
      request.headers['Content-Type'] = 'application/json';
      request.bodyBytes = utf8.encode(jsonEncode(body));
    }

    final int status;
    final Object? answer;
    try {
      final response = await _http.send(request).then(http.Response.fromStream).timeout(patience);
      status = response.statusCode;
      answer = response.bodyBytes.isEmpty ? null : jsonDecode(utf8.decode(response.bodyBytes));
    } on Exception {
      throw const NoAnswer();
    }

    if (status >= 200 && status < 300) {
      return answer is Map<String, dynamic> ? answer : const {}; // what is missing in it is found out where it is read
    }

    if (status == 401 && token != null) {
      throw const SessionOver();
    }

    // Only an answer with a code comes from the gateway's rules. Anything else (a proxy's page, a crash) says nothing about what happened.
    throw switch (answer) {
      {'error': {'code': final String code}} when code != 'INTERNAL_ERROR' => Refused(code),
      _ => const NoAnswer(),
    };
  }

  static T _read<T>(T Function() read) {
    try {
      return read();
    } on FormatException {
      throw const NoAnswer();
    } on TypeError {
      throw const NoAnswer();
    }
  }

  static Wallet _wallet(Map<String, dynamic> fields) {
    final cards = fields['cardMoney'] as Map<String, dynamic>;
    return Wallet(
      person: _person(fields['person'] as Map<String, dynamic>),
      balance: switch (fields['balances']) {
        [final only] => Money.read(only),
        final other => throw FormatException('Not one balance', other),
      },
      mostItMayHold: Money.read(fields['mostItMayHold']),
      topUps: [for (final topUp in cards['topUps'] as List<dynamic>) TopUp.read(topUp as Map<String, dynamic>)],
      sentBack: [for (final part in cards['sendBacks'] as List<dynamic>) SentBack.read(part as Map<String, dynamic>)],
    );
  }

  static Person _person(Map<String, dynamic> fields) {
    DateTime? at(String field) => fields[field] == null ? null : DateTime.parse(fields[field] as String);
    final (byStaff, byThemselves) = (at('frozenByUsAt'), at('frozenByYouAt'));
    final papers = switch (fields['status']) {
      'NoPapers' => Hurdle.noPapers,
      'UnderReview' => Hurdle.underReview,
      'NotAccepted' => Hurdle.notAccepted,
      'Approved' => null,
      'VisaOver' => Hurdle.visaOver,
      final status => throw FormatException('Unknown status', status),
    };
    return Person(
      email: fields['email'] as String,
      hurdle: byStaff != null
          ? Hurdle.frozenByStaff
          : byThemselves != null
          ? Hurdle.frozen
          : papers,
      passport: _ending(fields['passport'] as String?),
      visa: _ending(fields['visa'] as String?),
      name: fields['name'] as String?,
      visaUntil: at('visaUntil'),
      frozenAt: byStaff ?? byThemselves,
    );
  }

  /// The gateway writes the number of a passport or a visa as `XXXX0001`: it keeps only how it ends.
  static String? _ending(String? masked) => masked?.replaceFirst('XXXX', '');

  static Movement _movement(Map<String, dynamic> fields) => Movement(
    number: fields['number'] as int,
    kind: switch (fields['kind']) {
      'MoneyAdded' => MovementKind.added,
      'Payment' => MovementKind.paid,
      'SentBack' => MovementKind.sentBack,
      final kind => throw FormatException('Unknown movement', kind),
    },
    amount: Money.read(fields),
    description: fields['description'] as String,
    at: DateTime.parse(fields['at'] as String),
  );
}
