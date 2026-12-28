-- People's wallets, first step: what a person has in one currency, the movements that made it, and the books. The money itself is held by a
-- licensed company, never by us, and nobody real is in here: in the sandbox the gateway makes the names up. These wallets have a schema of
-- their own, so that they are not mixed up with merchants' settlement wallets, which are addresses for crypto. The database holds the rules
-- that keep the money right, whatever the code does: a balance starts empty, changes only by a movement, is always what its movements add up
-- to and never goes below nothing; movements are numbered without gaps, are made once for a request and never change; and each is in the
-- books with exactly its amount, in the account of what is owed to people, which nothing else touches. One transaction; records itself in
-- ops.schema_migration.

BEGIN;

CREATE SCHEMA wallet;

CREATE TABLE wallet.wallet (
    wallet_id UUID PRIMARY KEY,
    holder_name TEXT NOT NULL CHECK (holder_name ~ '^[^[:cntrl:]]{1,100}$' AND holder_name = btrim(holder_name)),
    opened_at TIMESTAMPTZ NOT NULL
);

-- What a wallet holds: one balance for each currency it can be spent in.
CREATE TABLE wallet.balance (
    wallet_id UUID NOT NULL REFERENCES wallet.wallet (wallet_id),
    asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    -- The licensed company that issues the wallet in this currency and holds the money.
    issuer TEXT NOT NULL CHECK (issuer ~ '^[a-z0-9][a-z0-9-]{0,62}$'),
    amount NUMERIC(38, 18) NOT NULL CHECK (amount >= 0),
    movement_count INTEGER NOT NULL,
    row_version INTEGER NOT NULL,
    PRIMARY KEY (wallet_id, asset_key)
);

CREATE TABLE wallet.movement (
    movement_id UUID PRIMARY KEY,
    wallet_id UUID NOT NULL,
    asset_key TEXT NOT NULL,
    number INTEGER NOT NULL,
    kind TEXT NOT NULL,
    -- More than nothing when money went in, less than nothing when it went out.
    change NUMERIC(38, 18) NOT NULL,
    balance_after NUMERIC(38, 18) NOT NULL CHECK (balance_after >= 0),
    description TEXT NOT NULL CHECK (description ~ '^[^[:cntrl:]]{1,100}$' AND description = btrim(description)),
    -- What the app asked for it with. The same request sent twice is one movement.
    request_id TEXT NOT NULL CHECK (length(request_id) BETWEEN 1 AND 255),
    occurred_at TIMESTAMPTZ NOT NULL,
    -- Each kind goes one way. A later step adds its own.
    CONSTRAINT ck_movement_kind CHECK (CASE kind WHEN 'MONEY_ADDED' THEN change > 0 WHEN 'PAYMENT' THEN change < 0 ELSE FALSE END),
    CONSTRAINT ux_movement_number UNIQUE (wallet_id, asset_key, number),
    CONSTRAINT ux_movement_request UNIQUE (wallet_id, request_id),
    CONSTRAINT fk_movement_balance FOREIGN KEY (wallet_id, asset_key) REFERENCES wallet.balance (wallet_id, asset_key)
);

CREATE FUNCTION wallet.guard_new_balance() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.amount <> 0 OR NEW.movement_count <> 0 OR NEW.row_version <> 1 THEN
        RAISE EXCEPTION 'the balance of wallet % starts empty', NEW.wallet_id USING ERRCODE = 'WA001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER balance_starts_empty BEFORE INSERT ON wallet.balance
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_new_balance();

CREATE FUNCTION wallet.guard_balance() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.wallet_id, NEW.asset_key, NEW.issuer) IS DISTINCT FROM (OLD.wallet_id, OLD.asset_key, OLD.issuer) THEN
        RAISE EXCEPTION 'whose a balance is, its currency and who holds the money never change' USING ERRCODE = 'WA001';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'the balance of wallet % changed without raising its version by one', OLD.wallet_id USING ERRCODE = 'WA001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER balance_guard BEFORE UPDATE ON wallet.balance
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_balance();

-- Each movement continues from the one before it. Two that are made from the same amount at the same moment have the same number, and
-- ux_movement_number lets only one of them be kept.
CREATE FUNCTION wallet.guard_new_movement() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    decimals SMALLINT;
    last_number INTEGER;
    last_amount NUMERIC(38, 18);
BEGIN
    SELECT scale INTO decimals FROM gateway.asset WHERE asset_key = NEW.asset_key;
    IF NEW.change <> round(NEW.change, decimals) THEN
        RAISE EXCEPTION 'movement % has more decimal places than % allows', NEW.movement_id, NEW.asset_key USING ERRCODE = 'WA002';
    END IF;

    SELECT number, balance_after INTO last_number, last_amount
      FROM wallet.movement
     WHERE wallet_id = NEW.wallet_id AND asset_key = NEW.asset_key
     ORDER BY number DESC
     LIMIT 1;
    IF NEW.number <> coalesce(last_number, 0) + 1 OR NEW.balance_after <> coalesce(last_amount, 0) + NEW.change THEN
        RAISE EXCEPTION 'movement % of wallet % does not continue from the one before it', NEW.number, NEW.wallet_id USING ERRCODE = 'WA002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER movement_continues BEFORE INSERT ON wallet.movement
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_new_movement();

-- At commit, a balance is what its last movement left. Run for a balance that was changed and for a movement that was made, so neither goes
-- without the other. (A new balance is empty, and so are its movements.)
CREATE FUNCTION wallet.assert_balance_is_its_movements() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    kept RECORD;
    last_number INTEGER;
    last_amount NUMERIC(38, 18);
BEGIN
    SELECT amount, movement_count INTO kept FROM wallet.balance WHERE wallet_id = NEW.wallet_id AND asset_key = NEW.asset_key;
    SELECT number, balance_after INTO last_number, last_amount
      FROM wallet.movement
     WHERE wallet_id = NEW.wallet_id AND asset_key = NEW.asset_key
     ORDER BY number DESC
     LIMIT 1;
    IF kept.amount <> coalesce(last_amount, 0) OR kept.movement_count <> coalesce(last_number, 0) THEN
        RAISE EXCEPTION 'wallet % has % % after % movements, but its movements end at % after %', NEW.wallet_id, kept.amount, NEW.asset_key,
            kept.movement_count, coalesce(last_amount, 0), coalesce(last_number, 0)
            USING ERRCODE = 'WA003';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER balance_is_its_movements
    AFTER UPDATE ON wallet.balance
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_balance_is_its_movements();

CREATE CONSTRAINT TRIGGER movement_makes_the_balance
    AFTER INSERT ON wallet.movement
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_balance_is_its_movements();

-- At commit, what the books say a movement changed of what is owed to people is exactly what it moved, in its own currency.
CREATE FUNCTION wallet.check_books_of_movement(subject UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    made RECORD;
    booked NUMERIC(38, 18);
    currencies TEXT;
BEGIN
    SELECT asset_key, change INTO made FROM wallet.movement WHERE movement_id = subject;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'only a movement of a wallet changes what is owed to people, and % is none', subject USING ERRCODE = 'WA004';
    END IF;

    SELECT coalesce(sum(CASE l.side WHEN 'CREDIT' THEN l.amount ELSE -l.amount END), 0), string_agg(DISTINCT l.asset_key, ' and ')
      INTO booked, currencies
      FROM ledger.journal_entry e
      JOIN ledger.journal_line l USING (entry_id)
     WHERE e.order_id = subject AND l.account_code = 'liabilities:wallet_balances';
    IF booked <> made.change OR currencies <> made.asset_key THEN
        RAISE EXCEPTION 'movement % moved % %, but the books say % %', subject, made.change, made.asset_key, booked, coalesce(currencies, made.asset_key)
            USING ERRCODE = 'WA004';
    END IF;
END $$;

CREATE FUNCTION wallet.assert_movement_is_in_the_books() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM wallet.check_books_of_movement(NEW.movement_id);
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER movement_is_in_the_books
    AFTER INSERT ON wallet.movement
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_movement_is_in_the_books();

CREATE FUNCTION wallet.assert_books_belong_to_a_movement() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM wallet.check_books_of_movement((SELECT order_id FROM ledger.journal_entry WHERE entry_id = NEW.entry_id));
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER journal_line_of_a_wallet_is_a_movement
    AFTER INSERT ON ledger.journal_line
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.account_code = 'liabilities:wallet_balances')
    EXECUTE FUNCTION wallet.assert_books_belong_to_a_movement();

-- A ledger entry belongs to an order, a crypto payment, a bank credit, or now a movement of a wallet. Checked at commit.
CREATE OR REPLACE FUNCTION ledger.assert_entry_subject_exists() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.crypto_payment WHERE payment_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.bank_credit WHERE credit_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.movement WHERE movement_id = NEW.order_id) THEN
        RAISE EXCEPTION 'journal entry % belongs to % which is neither an order, a crypto payment, a bank credit nor a movement of a wallet',
            NEW.entry_id, NEW.order_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NULL;
END $$;

-- What connects an app to a wallet. It is found by the SHA-256 of its token; the token itself is never stored.
CREATE TABLE wallet.session (
    session_id UUID PRIMARY KEY,
    token_sha256 BYTEA NOT NULL UNIQUE CHECK (octet_length(token_sha256) = 32),
    wallet_id UUID NOT NULL REFERENCES wallet.wallet (wallet_id),
    opened_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    ended_at TIMESTAMPTZ,
    CONSTRAINT ck_session_times CHECK (expires_at > opened_at AND (ended_at IS NULL OR ended_at >= opened_at))
);

CREATE FUNCTION wallet.guard_session() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.ended_at IS NOT NULL
       OR (NEW.session_id, NEW.token_sha256, NEW.wallet_id, NEW.opened_at, NEW.expires_at)
          IS DISTINCT FROM (OLD.session_id, OLD.token_sha256, OLD.wallet_id, OLD.opened_at, OLD.expires_at) THEN
        RAISE EXCEPTION 'a session of a wallet can only be ended, once' USING ERRCODE = 'WA005';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER session_guard BEFORE UPDATE ON wallet.session
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_session();

-- Wallets and what happened in them are kept: nothing is deleted, and neither a wallet nor a movement is changed.
CREATE TRIGGER wallet_append_only BEFORE UPDATE OR DELETE ON wallet.wallet
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER wallet_no_truncate BEFORE TRUNCATE ON wallet.wallet
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER balance_no_delete BEFORE DELETE ON wallet.balance
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER balance_no_truncate BEFORE TRUNCATE ON wallet.balance
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER movement_append_only BEFORE UPDATE OR DELETE ON wallet.movement
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER movement_no_truncate BEFORE TRUNCATE ON wallet.movement
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER session_no_delete BEFORE DELETE ON wallet.session
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER session_no_truncate BEFORE TRUNCATE ON wallet.session
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('040_wallets');

COMMIT;
