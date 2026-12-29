import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/data/wallet_model.dart';

/// Stands in for the gateway: it keeps wallets by the same rules, and can be told to say no or to get lost.
class PretendGateway {
  PretendGateway({this.pageSize = 50});

  final int pageSize;
  final List<http.Request> asked = [];
  final Map<String, _Kept> _wallets = {};
  DateTime now = DateTime.utc(2026, 12, 28, 9, 2);
  Money most = const Money(Money.rupee, 20000000);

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

  Iterable<http.Request> asksFor(String method, String path) =>
      asked.where((request) => request.method == method && request.url.path == path);

  String get token => _wallets.keys.last;

  Money get balance => _wallets.values.last.balance;

  /// As when the money is spent or added from somewhere else.
  void moveElsewhere(int units, {String description = 'Test money'}) => _wallets.values.last.move(units, description, now);

  /// As when 30 days are over, or the gateway was started again.
  void forgetEverybody() => _wallets.clear();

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
    if (what == 'POST /v1/sandbox/wallets') {
      final kept = _wallets['wls_${_wallets.length + 1}'] = _Kept('Test visitor 000${_wallets.length + 1}');
      return json({'token': _wallets.keys.last, 'expiresAt': '2027-01-27T09:02:00Z', 'wallet': _wallet(kept)}, 201);
    }

    final kept = _wallets[request.headers['Authorization']?.replaceFirst('Bearer ', '')];
    if (kept == null) {
      return http.Response('', 401);
    }

    switch (what) {
      case 'GET /v1/wallet':
        return json(_wallet(kept));
      case 'GET /v1/wallet/movements':
        final before = int.parse(request.url.queryParameters['before'] ?? '1000000');
        final found = kept.movements.reversed.where((movement) => movement['number'] as int < before);
        final shown = found.take(pageSize).toList();
        return json({'movements': shown, 'next': found.length > shown.length ? shown.last['number'] : null});
      case 'DELETE /v1/wallet/session':
        _wallets.removeWhere((_, wallet) => wallet == kept);
        return http.Response('', 204);
      case 'POST /v1/sandbox/wallet/money' || 'POST /v1/sandbox/wallet/payments':
        final key = request.headers['Idempotency-Key'];
        if (key == null) {
          return refusal('IDEMPOTENCY_KEY_REQUIRED');
        }
        if (kept.byKey[key] case final made?) {
          return json(made, 201);
        }
        final body = jsonDecode(request.body) as Map<String, dynamic>;
        final amount = Money.fromGateway(Money.rupee, body['amount'] as String);
        final shop = body['shop'] as String?;
        if (shop != null && amount > kept.balance) {
          return refusal('NOT_ENOUGH_MONEY');
        }
        if (shop == null && kept.balance + amount > most) {
          return refusal('WALLET_FULL');
        }
        return json(kept.byKey[key] = kept.move(shop == null ? amount.units : -amount.units, shop ?? 'Test money', now), 201);
      default:
        return http.Response('', 404);
    }
  }

  Map<String, Object?> _wallet(_Kept kept) => {
    'walletId': '7d3c1f4e-0000-4000-8000-000000000001',
    'holderName': kept.holder,
    'openedAt': '2026-12-28T09:00:00Z',
    'balances': [
      {'asset': kept.balance.asset, 'amount': kept.balance.toGateway()},
    ],
    'mostItMayHold': {'asset': most.asset, 'amount': most.toGateway()},
  };

  static http.Response json(Object body, [int status = 200]) =>
      http.Response.bytes(utf8.encode(jsonEncode(body)), status, headers: const {'content-type': 'application/json; charset=utf-8'});

  static http.Response refusal(String code, [int status = 422]) => json({
    'error': {'code': code, 'message': 'What a developer reads.'},
  }, status);
}

class _Kept {
  _Kept(this.holder);

  final String holder;
  final List<Map<String, Object?>> movements = [];
  final Map<String, Map<String, Object?>> byKey = {};
  Money balance = const Money(Money.rupee, 0);

  Map<String, Object?> move(int units, String description, DateTime at) {
    balance = Money(balance.asset, balance.units + units);
    final made = {
      'movementId': '7d3c1f4e-0000-4000-9000-${'${movements.length + 1}'.padLeft(12, '0')}',
      'number': movements.length + 1,
      'kind': units > 0 ? 'MoneyAdded' : 'Payment',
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
