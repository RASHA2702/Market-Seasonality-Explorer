-- Money that people add to their wallet with a card from abroad (wallet, step 3). One transaction; records itself in ops.schema_migration.
--
-- A top-up begins as an offer: what it costs, which never changes. Somebody agrees by giving a card. Their bank says yes, says no, or asks
-- them for a code. Only then is the money taken and put into the wallet, or given back to the card. The database holds the rules that keep
-- the money right, whatever the code does: the card pays exactly what the rate that was shown makes of it; no step is left out or taken
-- back; a wallet has one card under way at a time; and in the books is exactly what was taken from cards and is neither in a wallet nor back
-- on the card. Of a card it keeps the brand, the last four digits and the country, and refuses anything that could be a whole number.

BEGIN;

CREATE TABLE wallet.top_up (
    top_up_id UUID PRIMARY KEY,
    wallet_id UUID NOT NULL,
    -- What goes into the wallet, our fee for it and the GST on that fee, all in the wallet's currency.
    asset_key TEXT NOT NULL,
    amount NUMERIC(38, 18) NOT NULL CHECK (amount > 0),
    fee NUMERIC(38, 18) NOT NULL CHECK (fee >= 0),
    tax NUMERIC(38, 18) NOT NULL CHECK (tax >= 0),
    -- What one unit of the card's currency was worth, what the person gets for it, and what the card pays for all three together.
    market_rate NUMERIC(38, 18) NOT NULL,
    rate NUMERIC(38, 18) NOT NULL,
    card_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    charged NUMERIC(38, 18) NOT NULL,
    offered_at TIMESTAMPTZ NOT NULL,
    held_until TIMESTAMPTZ NOT NULL,
    status TEXT NOT NULL CHECK (status IN (
        'OFFERED', 'STARTED', 'AWAITING_CODE', 'APPROVED', 'TAKEN', 'ADDED', 'NOT_TAKEN', 'RETURNING', 'RETURNED')),
    since TIMESTAMPTZ NOT NULL,
    -- The card, from when it was given until when its bank and its owner have time.
    card_label TEXT CHECK (length(card_label) BETWEEN 1 AND 64 AND card_label !~ '[0-9]([ -]?[0-9]){12}'),
    card_brand TEXT CHECK (length(card_brand) BETWEEN 1 AND 32 AND card_brand !~ '[0-9]([ -]?[0-9]){12}'),
    card_last4 TEXT CHECK (card_last4 ~ '^[0-9]{4}$'),
    card_country TEXT CHECK (card_country ~ '^[A-Z]{2}$'),
    started_at TIMESTAMPTZ,
    answer_by TIMESTAMPTZ,
    -- What the card network calls the payment, how often the bank's code can still be typed, and when the network took the money.
    rail_reference TEXT UNIQUE CHECK (length(rail_reference) BETWEEN 1 AND 128),
    tries_left INTEGER CHECK (tries_left >= 0),
    taken_at TIMESTAMPTZ,
    movement_id UUID UNIQUE REFERENCES wallet.movement (movement_id),
    -- Why nothing was taken, or why it went back.
    reason TEXT CHECK (length(reason) BETWEEN 1 AND 64 AND reason !~ '[0-9]([ -]?[0-9]){12}'),
    row_version INTEGER NOT NULL,
    CONSTRAINT fk_top_up_balance FOREIGN KEY (wallet_id, asset_key) REFERENCES wallet.balance (wallet_id, asset_key),
    CONSTRAINT ck_top_up_rate CHECK (market_rate >= rate),
    CONSTRAINT ck_top_up_held CHECK (held_until > offered_at),
    -- What is known at each step: no more and no less.
    CONSTRAINT ck_top_up_card CHECK (CASE status
        WHEN 'OFFERED' THEN num_nonnulls(card_label, card_brand, card_last4, card_country, started_at, answer_by) = 0
        ELSE num_nulls(card_label, started_at, answer_by) = 0 AND started_at < held_until AND answer_by > started_at END),
    CONSTRAINT ck_top_up_bank CHECK (CASE
        WHEN status IN ('OFFERED', 'STARTED') THEN num_nonnulls(rail_reference, tries_left) = 0
        WHEN status = 'AWAITING_CODE' THEN num_nulls(rail_reference, tries_left) = 0 AND tries_left >= 1
        WHEN status = 'NOT_TAKEN' THEN rail_reference IS NOT NULL OR tries_left IS NULL
        ELSE rail_reference IS NOT NULL END),
    CONSTRAINT ck_top_up_taken CHECK ((taken_at IS NOT NULL) = (status IN ('TAKEN', 'ADDED', 'RETURNING', 'RETURNED'))),
    CONSTRAINT ck_top_up_added CHECK ((movement_id IS NOT NULL) = (status = 'ADDED')),
    CONSTRAINT ck_top_up_reason CHECK ((reason IS NOT NULL) = (status IN ('NOT_TAKEN', 'RETURNING', 'RETURNED')))
);
-- One offer and one card under way for each wallet.
CREATE UNIQUE INDEX uq_top_up_offer ON wallet.top_up (wallet_id) WHERE status = 'OFFERED';
CREATE UNIQUE INDEX uq_top_up_under_way ON wallet.top_up (wallet_id) WHERE status IN ('STARTED', 'AWAITING_CODE', 'APPROVED', 'TAKEN');
CREATE INDEX ix_top_up_card ON wallet.top_up (wallet_id, started_at) WHERE started_at IS NOT NULL;
CREATE INDEX ix_top_up_unfinished ON wallet.top_up (since) WHERE status IN ('STARTED', 'AWAITING_CODE', 'APPROVED', 'TAKEN', 'RETURNING');

CREATE FUNCTION wallet.guard_top_up() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    decimals SMALLINT;
    card_decimals SMALLINT;
    total NUMERIC;
BEGIN
    IF TG_OP = 'DELETE' THEN
        -- Nobody agreed to an offer that is replaced by another, so there is nothing to remember.
        IF OLD.status <> 'OFFERED' THEN
            RAISE EXCEPTION 'top-up % is kept, because a card was given for it', OLD.top_up_id USING ERRCODE = 'WA010';
        END IF;
        RETURN OLD;
    END IF;

    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'OFFERED' OR NEW.row_version <> 1 THEN
            RAISE EXCEPTION 'top-up % has to begin as an offer', NEW.top_up_id USING ERRCODE = 'WA010';
        END IF;

        SELECT scale INTO decimals FROM gateway.asset WHERE asset_key = NEW.asset_key;
        SELECT scale INTO card_decimals FROM gateway.asset WHERE asset_key = NEW.card_asset_key;
        IF (NEW.amount, NEW.fee, NEW.tax, NEW.charged)
           <> (round(NEW.amount, decimals), round(NEW.fee, decimals), round(NEW.tax, decimals), round(NEW.charged, card_decimals)) THEN
            RAISE EXCEPTION 'top-up % has more decimal places than its currencies allow', NEW.top_up_id USING ERRCODE = 'WA010';
        END IF;

        -- Rounded up, and only once: the smallest unit less would not be enough.
        total := NEW.amount + NEW.fee + NEW.tax;
        IF NEW.charged * NEW.rate < total OR (NEW.charged - power(10::NUMERIC, -card_decimals)) * NEW.rate >= total THEN
            RAISE EXCEPTION 'top-up %: % % is not what % % costs at %', NEW.top_up_id, NEW.charged, NEW.card_asset_key, total, NEW.asset_key, NEW.rate
                USING ERRCODE = 'WA010';
        END IF;

        RETURN NEW;
    END IF;

    IF (NEW.top_up_id, NEW.wallet_id, NEW.asset_key, NEW.amount, NEW.fee, NEW.tax, NEW.market_rate, NEW.rate, NEW.card_asset_key, NEW.charged,
        NEW.offered_at, NEW.held_until)
       IS DISTINCT FROM
       (OLD.top_up_id, OLD.wallet_id, OLD.asset_key, OLD.amount, OLD.fee, OLD.tax, OLD.market_rate, OLD.rate, OLD.card_asset_key, OLD.charged,
        OLD.offered_at, OLD.held_until) THEN
        RAISE EXCEPTION 'top-up %: what was offered never changes', OLD.top_up_id USING ERRCODE = 'WA010';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'top-up % was changed by somebody else in the meantime', OLD.top_up_id USING ERRCODE = 'WA010';
    END IF;

    IF OLD.status <> 'OFFERED'
       AND (NEW.card_label, NEW.card_brand, NEW.card_last4, NEW.card_country, NEW.started_at, NEW.answer_by)
           IS DISTINCT FROM (OLD.card_label, OLD.card_brand, OLD.card_last4, OLD.card_country, OLD.started_at, OLD.answer_by) THEN
        RAISE EXCEPTION 'top-up %: the card stays the one that was given', OLD.top_up_id USING ERRCODE = 'WA010';
    END IF;

    IF (OLD.rail_reference IS NOT NULL AND NEW.rail_reference IS DISTINCT FROM OLD.rail_reference)
       OR NEW.taken_at <> OLD.taken_at OR NEW.reason <> OLD.reason THEN
        RAISE EXCEPTION 'top-up %: what is known about it never changes', OLD.top_up_id USING ERRCODE = 'WA010';
    END IF;

    IF OLD.tries_left IS NOT NULL AND coalesce(NEW.tries_left > OLD.tries_left, TRUE) THEN
        RAISE EXCEPTION 'top-up %: a code that was typed stays counted', OLD.top_up_id USING ERRCODE = 'WA010';
    END IF;

    IF NEW.status = OLD.status THEN
        -- The bank did not accept the code, and there is another try.
        IF OLD.status <> 'AWAITING_CODE' OR NEW.tries_left <> OLD.tries_left - 1 OR NEW.since <> OLD.since THEN
            RAISE EXCEPTION 'top-up % is % already', OLD.top_up_id, OLD.status USING ERRCODE = 'WA010';
        END IF;
    ELSIF (OLD.status, NEW.status) NOT IN (
        ('OFFERED', 'STARTED'),
        ('STARTED', 'AWAITING_CODE'), ('STARTED', 'APPROVED'), ('STARTED', 'NOT_TAKEN'),
        ('AWAITING_CODE', 'APPROVED'), ('AWAITING_CODE', 'NOT_TAKEN'),
        ('APPROVED', 'TAKEN'),
        ('TAKEN', 'ADDED'), ('TAKEN', 'RETURNING'),
        ('RETURNING', 'RETURNED')) THEN
        RAISE EXCEPTION 'top-up % cannot go from % to %', OLD.top_up_id, OLD.status, NEW.status USING ERRCODE = 'WA010';
    END IF;

    RETURN NEW;
END $$;
CREATE TRIGGER top_up_guard BEFORE INSERT OR UPDATE OR DELETE ON wallet.top_up
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_top_up();
CREATE TRIGGER top_up_no_truncate BEFORE TRUNCATE ON wallet.top_up
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- At commit, the books say about a top-up exactly what happened to it. The card's money is owed to its owner from when it was taken until it
-- is in the wallet or back on the card, and our fee and the tax on it are earned with the movement that puts the money into the wallet. The
-- subject is a top-up or its movement: the entry of a movement belongs to the movement.
CREATE FUNCTION wallet.check_books_of_top_up(subject UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    made wallet.top_up;
    wrong TEXT;
BEGIN
    SELECT * INTO made FROM wallet.top_up WHERE top_up_id = subject OR movement_id = subject;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'only money that is added with a card changes what these accounts say, and % is none', subject USING ERRCODE = 'WA010';
    END IF;

    IF made.status = 'ADDED' AND NOT EXISTS (
        SELECT FROM wallet.movement
         WHERE movement_id = made.movement_id AND wallet_id = made.wallet_id AND asset_key = made.asset_key AND kind = 'MONEY_ADDED'
           AND change = made.amount) THEN
        RAISE EXCEPTION 'top-up %: its movement did not put % % into this wallet', made.top_up_id, made.amount, made.asset_key USING ERRCODE = 'WA010';
    END IF;

    SELECT string_agg(format('%s %s %s instead of %s', side, account_code, coalesce(booked.amount, 0), coalesce(expected.amount, 0)), ', ')
      INTO wrong
      FROM (VALUES
               ('liabilities:wallet_card_money', made.card_asset_key, 'CREDIT', CASE WHEN made.taken_at IS NULL THEN 0 ELSE made.charged END),
               ('liabilities:wallet_card_money', made.card_asset_key, 'DEBIT', CASE WHEN made.status IN ('ADDED', 'RETURNED') THEN made.charged ELSE 0 END),
               ('revenue:wallet_fees', made.asset_key, 'CREDIT', CASE made.status WHEN 'ADDED' THEN made.fee ELSE 0 END),
               ('liabilities:wallet_gst_payable', made.asset_key, 'CREDIT', CASE made.status WHEN 'ADDED' THEN made.tax ELSE 0 END)
           ) AS expected (account_code, asset_key, side, amount)
      FULL JOIN (
          SELECT l.account_code, l.asset_key, l.side, sum(l.amount) AS amount
            FROM ledger.journal_entry e
            JOIN ledger.journal_line l USING (entry_id)
           WHERE e.order_id IN (made.top_up_id, made.movement_id)
             AND l.account_code IN ('liabilities:wallet_card_money', 'revenue:wallet_fees', 'liabilities:wallet_gst_payable')
           GROUP BY l.account_code, l.asset_key, l.side
           ) AS booked USING (account_code, asset_key, side)
     WHERE coalesce(booked.amount, 0) <> coalesce(expected.amount, 0);
    IF wrong IS NOT NULL THEN
        RAISE EXCEPTION 'top-up % is %, but the books say: %', made.top_up_id, made.status, wrong USING ERRCODE = 'WA010';
    END IF;
END $$;

CREATE FUNCTION wallet.assert_top_up_is_in_the_books() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM wallet.check_books_of_top_up(NEW.top_up_id);
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER top_up_is_in_the_books
    AFTER UPDATE ON wallet.top_up
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_top_up_is_in_the_books();

CREATE FUNCTION wallet.assert_books_belong_to_a_top_up() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM wallet.check_books_of_top_up((SELECT order_id FROM ledger.journal_entry WHERE entry_id = NEW.entry_id));
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER journal_line_of_a_card_is_a_top_up
    AFTER INSERT ON ledger.journal_line
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.account_code IN ('liabilities:wallet_card_money', 'revenue:wallet_fees', 'liabilities:wallet_gst_payable'))
    EXECUTE FUNCTION wallet.assert_books_belong_to_a_top_up();

-- A ledger entry belongs to an order, a crypto payment, a bank credit, a movement of a wallet, or now a top-up. Checked at commit.
CREATE OR REPLACE FUNCTION ledger.assert_entry_subject_exists() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.crypto_payment WHERE payment_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.bank_credit WHERE credit_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.movement WHERE movement_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM wallet.top_up WHERE top_up_id = NEW.order_id) THEN
        RAISE EXCEPTION 'journal entry % belongs to % which is neither an order, a crypto payment, a bank credit, a movement of a wallet nor a top-up',
            NEW.entry_id, NEW.order_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NULL;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('044_wallet_top_ups');

COMMIT;
