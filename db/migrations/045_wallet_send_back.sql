-- What is left in a wallet goes back to the cards it came from (wallet, step 3). One transaction; records itself in ops.schema_migration.
--
-- A person is offered what each card gets, which never changes, and agrees to all of it or to nothing. The money then leaves the wallet at
-- once, so that nobody can spend it as well, and is owed to them in the card's currency until the card has it. The database holds the rules
-- that keep the money right, whatever the code does: a card gets exactly what the rate that was shown makes of the money, and never more than
-- it paid; no step is left out or taken back; what leaves a wallet for a card is on its way to one, with its movement and its books; and money
-- goes back also after the visa has ended, but not out of a frozen wallet, nor to somebody whom staff no longer approve of.

BEGIN;

CREATE TABLE wallet.send_back (
    send_back_id UUID PRIMARY KEY,
    -- The same for all that were offered together.
    offer_id UUID NOT NULL,
    wallet_id UUID NOT NULL,
    -- What the card paid for, and what the money goes back for.
    top_up_id UUID NOT NULL REFERENCES wallet.top_up (top_up_id),
    -- What leaves the wallet, in its currency.
    asset_key TEXT NOT NULL,
    amount NUMERIC(38, 18) NOT NULL,
    -- What one unit of the card's currency was worth, what it costs the person, and what the card gets.
    market_rate NUMERIC(38, 18) NOT NULL CHECK (market_rate > 0),
    rate NUMERIC(38, 18) NOT NULL,
    card_asset_key TEXT NOT NULL,
    returned NUMERIC(38, 18) NOT NULL CHECK (returned > 0),
    offered_at TIMESTAMPTZ NOT NULL,
    held_until TIMESTAMPTZ NOT NULL,
    status TEXT NOT NULL CHECK (status IN ('OFFERED', 'RETURNING', 'RETURNED')),
    since TIMESTAMPTZ NOT NULL,
    movement_id UUID UNIQUE REFERENCES wallet.movement (movement_id),
    row_version INTEGER NOT NULL,
    CONSTRAINT ck_send_back_rate CHECK (rate >= market_rate),
    CONSTRAINT ck_send_back_held CHECK (held_until > offered_at),
    CONSTRAINT ck_send_back_movement CHECK ((movement_id IS NOT NULL) = (status <> 'OFFERED'))
);
-- What a card paid is offered to it once at a time. So two offers for the same card that come at the same moment are looked at one after the
-- other, and the second one sees what the first one sent back.
CREATE UNIQUE INDEX uq_send_back_offer ON wallet.send_back (top_up_id) WHERE status = 'OFFERED';
CREATE INDEX ix_send_back_top_up ON wallet.send_back (top_up_id);
CREATE INDEX ix_send_back_offer ON wallet.send_back (offer_id);
CREATE INDEX ix_send_back_wallet ON wallet.send_back (wallet_id);
CREATE INDEX ix_send_back_unfinished ON wallet.send_back (since) WHERE status = 'RETURNING';

CREATE FUNCTION wallet.guard_send_back() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    paid wallet.top_up;
    decimals SMALLINT;
    card_decimals SMALLINT;
    lost NUMERIC;
BEGIN
    IF TG_OP = 'DELETE' THEN
        -- Nobody agreed to an offer that is replaced by another, so there is nothing to remember.
        IF OLD.status <> 'OFFERED' THEN
            RAISE EXCEPTION 'sending back % is kept, because somebody agreed to it', OLD.send_back_id USING ERRCODE = 'WA011';
        END IF;
        RETURN OLD;
    END IF;

    SELECT * INTO paid FROM wallet.top_up WHERE top_up_id = NEW.top_up_id;
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'OFFERED' OR NEW.row_version <> 1 THEN
            RAISE EXCEPTION 'sending back % has to begin as an offer', NEW.send_back_id USING ERRCODE = 'WA011';
        END IF;

        IF (paid.status, paid.wallet_id, paid.asset_key, paid.card_asset_key)
           IS DISTINCT FROM ('ADDED', NEW.wallet_id, NEW.asset_key, NEW.card_asset_key) THEN
            RAISE EXCEPTION 'sending back %: no card put such money into wallet % with top-up %', NEW.send_back_id, NEW.wallet_id, NEW.top_up_id
                USING ERRCODE = 'WA011';
        END IF;

        SELECT scale INTO decimals FROM gateway.asset WHERE asset_key = NEW.asset_key;
        SELECT scale INTO card_decimals FROM gateway.asset WHERE asset_key = NEW.card_asset_key;
        IF (NEW.amount, NEW.returned) <> (round(NEW.amount, decimals), round(NEW.returned, card_decimals)) THEN
            RAISE EXCEPTION 'sending back % has more decimal places than its currencies allow', NEW.send_back_id USING ERRCODE = 'WA011';
        END IF;

        -- The card gets no more than the money is worth, and what is lost by rounding is less than the smallest coin of one of the two.
        lost := NEW.amount - NEW.returned * NEW.rate;
        IF lost < 0 OR lost >= greatest(power(10::NUMERIC, -card_decimals) * NEW.rate, power(10::NUMERIC, -decimals)) THEN
            RAISE EXCEPTION 'sending back %: % % is not what % % is worth at %', NEW.send_back_id, NEW.returned, NEW.card_asset_key, NEW.amount,
                NEW.asset_key, NEW.rate
                USING ERRCODE = 'WA011';
        END IF;

        RETURN NEW;
    END IF;

    IF (NEW.send_back_id, NEW.offer_id, NEW.wallet_id, NEW.top_up_id, NEW.asset_key, NEW.amount, NEW.market_rate, NEW.rate, NEW.card_asset_key,
        NEW.returned, NEW.offered_at, NEW.held_until)
       IS DISTINCT FROM
       (OLD.send_back_id, OLD.offer_id, OLD.wallet_id, OLD.top_up_id, OLD.asset_key, OLD.amount, OLD.market_rate, OLD.rate, OLD.card_asset_key,
        OLD.returned, OLD.offered_at, OLD.held_until) THEN
        RAISE EXCEPTION 'sending back %: what was offered never changes', OLD.send_back_id USING ERRCODE = 'WA011';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'sending back % was changed by somebody else in the meantime', OLD.send_back_id USING ERRCODE = 'WA011';
    END IF;

    IF (OLD.status, NEW.status) NOT IN (('OFFERED', 'RETURNING'), ('RETURNING', 'RETURNED')) THEN
        RAISE EXCEPTION 'sending back % cannot go from % to %', OLD.send_back_id, OLD.status, NEW.status USING ERRCODE = 'WA011';
    END IF;

    IF NEW.movement_id <> OLD.movement_id THEN
        RAISE EXCEPTION 'sending back %: its movement stays the same', OLD.send_back_id USING ERRCODE = 'WA011';
    END IF;

    IF NEW.status = 'RETURNING' THEN
        IF NEW.since >= NEW.held_until THEN
            RAISE EXCEPTION 'sending back %: the offer was over', OLD.send_back_id USING ERRCODE = 'WA011';
        END IF;

        IF EXISTS (
            SELECT FROM wallet.send_back
             WHERE top_up_id = NEW.top_up_id AND status <> 'OFFERED'
            HAVING coalesce(sum(amount), 0) + NEW.amount > paid.amount OR coalesce(sum(returned), 0) + NEW.returned > paid.charged) THEN
            RAISE EXCEPTION 'sending back %: with what went back before, that is more than the card paid for top-up %', OLD.send_back_id,
                OLD.top_up_id
                USING ERRCODE = 'WA011';
        END IF;
    END IF;

    RETURN NEW;
END $$;
CREATE TRIGGER send_back_guard BEFORE INSERT OR UPDATE OR DELETE ON wallet.send_back
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_send_back();
CREATE TRIGGER send_back_no_truncate BEFORE TRUNCATE ON wallet.send_back
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- Money that goes back to a card is a movement out of the wallet, of a kind of its own.
ALTER TABLE wallet.movement
    DROP CONSTRAINT ck_movement_kind,
    ADD CONSTRAINT ck_movement_kind CHECK (
        CASE kind WHEN 'MONEY_ADDED' THEN change > 0 WHEN 'PAYMENT' THEN change < 0 WHEN 'SENT_BACK' THEN change < 0 ELSE FALSE END);

-- Whether, as far as somebody's papers go, what is left may go back to the cards it came from: once staff have approved papers of theirs, also
-- after the visa has ended and while newer papers wait. Not while that approval is taken back, nor when the last papers say that nobody may
-- deal with this person, whom staff have to look at first.
CREATE FUNCTION wallet.money_may_go_back(whose UUID) RETURNS BOOLEAN LANGUAGE sql STABLE AS $$
    SELECT coalesce(
        (SELECT NOT findings && ARRAY['PASSPORT_REPORTED_LOST', 'ON_SANCTIONS_LIST']
           FROM wallet.person_check
          WHERE wallet_id = whose
          ORDER BY check_number DESC
          LIMIT 1)
        AND
        (SELECT status <> 'REVOKED'
           FROM wallet.person_check
          WHERE wallet_id = whose AND status IN ('APPROVED', 'REVOKED', 'REPLACED')
          ORDER BY check_number DESC
          LIMIT 1),
        FALSE) $$;

-- Money comes in and is spent only while the person's papers are approved and their visa runs. It goes back to a card also after that. None
-- of it moves in a wallet that is frozen or nobody's. The person's row is locked, so that a freeze or a decision that comes at the same
-- moment is either seen here or waits until this movement is done.
CREATE OR REPLACE FUNCTION wallet.guard_whose_money_moves() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    is_frozen BOOLEAN;
BEGIN
    SELECT frozen_by_holder_at IS NOT NULL OR frozen_by_staff_at IS NOT NULL INTO is_frozen
    FROM wallet.holder WHERE wallet_id = NEW.wallet_id FOR SHARE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'wallet % is nobody''s', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    IF is_frozen THEN
        RAISE EXCEPTION 'wallet % is frozen', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    IF NEW.kind = 'SENT_BACK' THEN
        IF NOT wallet.money_may_go_back(NEW.wallet_id) THEN
            RAISE EXCEPTION 'wallet %: the papers of its owner let no money go back', NEW.wallet_id USING ERRCODE = 'WA007';
        END IF;
    ELSIF NOT EXISTS (
        SELECT FROM wallet.person_check
        WHERE wallet_id = NEW.wallet_id AND status = 'APPROVED' AND visa_until >= wallet.day_in_india(NEW.occurred_at)) THEN
        RAISE EXCEPTION 'wallet %: the papers of its owner let no money move', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    RETURN NEW;
END $$;

-- At commit, money that left a wallet for a card is on its way to one, together with all that was offered with it, and the books say exactly
-- what happened: it is owed to its owner in the card's currency from when it left the wallet until the card has it, and nobody earns anything
-- with that. The subject is a sending back or its movement: the entry of a movement belongs to the movement.
CREATE FUNCTION wallet.check_books_of_send_back(subject UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    made wallet.send_back;
    wrong TEXT;
BEGIN
    SELECT * INTO made FROM wallet.send_back WHERE send_back_id = subject OR movement_id = subject;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'movement % sent money back to no card', subject USING ERRCODE = 'WA011';
    END IF;

    IF made.status <> 'OFFERED' AND NOT EXISTS (
        SELECT FROM wallet.movement
         WHERE movement_id = made.movement_id AND wallet_id = made.wallet_id AND asset_key = made.asset_key AND kind = 'SENT_BACK'
           AND change = -made.amount) THEN
        RAISE EXCEPTION 'sending back %: its movement did not take % % out of this wallet', made.send_back_id, made.amount, made.asset_key
            USING ERRCODE = 'WA011';
    END IF;

    IF made.status <> 'OFFERED' AND EXISTS (SELECT FROM wallet.send_back WHERE offer_id = made.offer_id AND status = 'OFFERED') THEN
        RAISE EXCEPTION 'sending back %: only a part of what was offered with it left the wallet', made.send_back_id USING ERRCODE = 'WA011';
    END IF;

    SELECT string_agg(format('%s %s %s instead of %s', side, account_code, coalesce(booked.amount, 0), coalesce(expected.amount, 0)), ', ')
      INTO wrong
      FROM (VALUES
               ('liabilities:wallet_card_money', made.card_asset_key, 'CREDIT', CASE made.status WHEN 'OFFERED' THEN 0 ELSE made.returned END),
               ('liabilities:wallet_card_money', made.card_asset_key, 'DEBIT', CASE made.status WHEN 'RETURNED' THEN made.returned ELSE 0 END)
           ) AS expected (account_code, asset_key, side, amount)
      FULL JOIN (
          SELECT l.account_code, l.asset_key, l.side, sum(l.amount) AS amount
            FROM ledger.journal_entry e
            JOIN ledger.journal_line l USING (entry_id)
           WHERE e.order_id IN (made.send_back_id, made.movement_id)
             AND l.account_code IN ('liabilities:wallet_card_money', 'revenue:wallet_fees', 'liabilities:wallet_gst_payable')
           GROUP BY l.account_code, l.asset_key, l.side
           ) AS booked USING (account_code, asset_key, side)
     WHERE coalesce(booked.amount, 0) <> coalesce(expected.amount, 0);
    IF wrong IS NOT NULL THEN
        RAISE EXCEPTION 'sending back % is %, but the books say: %', made.send_back_id, made.status, wrong USING ERRCODE = 'WA011';
    END IF;
END $$;

-- For a step of a sending back, and for a movement that takes money back to a card: both have the movement.
CREATE FUNCTION wallet.assert_send_back_is_in_the_books() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM wallet.check_books_of_send_back(NEW.movement_id);
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER send_back_is_in_the_books
    AFTER UPDATE ON wallet.send_back
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_send_back_is_in_the_books();
CREATE CONSTRAINT TRIGGER movement_goes_back_to_a_card
    AFTER INSERT ON wallet.movement
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.kind = 'SENT_BACK')
    EXECUTE FUNCTION wallet.assert_send_back_is_in_the_books();

-- What the books say about money between cards and wallets belongs to a top-up, or now to a sending back.
CREATE OR REPLACE FUNCTION wallet.assert_books_belong_to_a_top_up() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    subject UUID;
BEGIN
    SELECT order_id INTO subject FROM ledger.journal_entry WHERE entry_id = NEW.entry_id;
    IF EXISTS (SELECT FROM wallet.send_back WHERE send_back_id = subject OR movement_id = subject) THEN
        PERFORM wallet.check_books_of_send_back(subject);
    ELSE
        PERFORM wallet.check_books_of_top_up(subject);
    END IF;
    RETURN NULL;
END $$;
ALTER FUNCTION wallet.assert_books_belong_to_a_top_up() RENAME TO assert_books_belong_to_card_money;
ALTER TRIGGER journal_line_of_a_card_is_a_top_up ON ledger.journal_line RENAME TO journal_line_of_a_card_is_card_money;

-- A ledger entry belongs to an order, a crypto payment, a bank credit, a movement of a wallet, a top-up, or now a sending back. Checked at
-- commit.
CREATE OR REPLACE FUNCTION ledger.assert_entry_subject_exists() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.crypto_payment WHERE payment_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.bank_credit WHERE credit_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.movement WHERE movement_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.top_up WHERE top_up_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.send_back WHERE send_back_id = NEW.order_id) THEN
        RAISE EXCEPTION 'journal entry % belongs to % which is neither an order, a crypto payment, a bank credit, a movement of a wallet, a top-up nor a sending back',
            NEW.entry_id, NEW.order_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NULL;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('045_wallet_send_back');

COMMIT;
