-- Refunds, disputes and partial refunds (milestone M3), third part: what can happen to a dispute. The merchant answers an open
-- dispute once, with evidence, before the card network's deadline, or accepts it; a dispute nobody answered by the deadline is
-- lost; and the network rules, for the merchant (only on a dispute it answered) or against it (on any dispute still going). A
-- won or lost dispute is the end. The database holds the rules that keep this right, whatever the code does: a step is allowed
-- only for its cause (an answer or an acceptance only before the deadline, the deadline's loss only at or after it), the
-- merchant's answer is kept once and never changed and is there exactly when the history says the merchant answered, the
-- network's ruling is dated exactly when the history says it ruled, and a dispute that has ended never changes. One
-- transaction; records itself in ops.schema_migration.

BEGIN;

INSERT INTO gateway.card_dispute_status (status, is_terminal) VALUES
    ('UNDER_REVIEW', FALSE),
    ('WON', TRUE),
    ('LOST', TRUE);

-- A step is allowed for a cause: the same move for another reason is another step.
ALTER TABLE gateway.card_dispute_event DROP CONSTRAINT fk_card_dispute_event_transition;
ALTER TABLE gateway.card_dispute_transition DROP CONSTRAINT card_dispute_transition_pkey;
ALTER TABLE gateway.card_dispute_transition
    ADD COLUMN reason TEXT NOT NULL CHECK (reason ~ '^[A-Z][A-Z0-9_]{1,63}$'),
    ADD PRIMARY KEY (from_status, to_status, reason);

INSERT INTO gateway.card_dispute_transition (from_status, to_status, reason) VALUES
    ('OPEN', 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED'),
    ('OPEN', 'LOST', 'DISPUTE_ACCEPTED'),
    ('OPEN', 'LOST', 'DEADLINE_PASSED'),
    ('OPEN', 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT'),
    ('UNDER_REVIEW', 'WON', 'NETWORK_RULED_FOR_MERCHANT'),
    ('UNDER_REVIEW', 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT');

ALTER TABLE gateway.card_dispute_event
    ADD CONSTRAINT fk_card_dispute_event_transition FOREIGN KEY (from_status, to_status, reason)
        REFERENCES gateway.card_dispute_transition (from_status, to_status, reason),
    -- The first step has no step before it, so it is not one of the transitions: it is the dispute opening.
    ADD CONSTRAINT ck_card_dispute_event_opening CHECK (from_status IS NOT NULL OR (to_status = 'OPEN' AND reason = 'DISPUTE_OPENED'));

-- When the network ruled, by its clock: only a dispute it ruled on has one, and never from before the dispute opened. Which
-- disputes the network ruled on is checked against the history at commit, below.
ALTER TABLE gateway.card_dispute
    ADD COLUMN decided_at TIMESTAMPTZ,
    ADD CONSTRAINT ck_card_dispute_decided CHECK (decided_at IS NULL OR (decided_at >= opened_at AND status IN ('WON', 'LOST')));

-- Disputes still open are swept for their deadline, and disputes the network ruled on are listed for the daily report.
CREATE INDEX ix_card_dispute_open_deadline ON gateway.card_dispute (respond_by) WHERE status = 'OPEN';
CREATE INDEX ix_card_dispute_decided_at ON gateway.card_dispute (decided_at) WHERE decided_at IS NOT NULL;

-- The merchant's answer: its own words, as plain text without a card number, kept once and never changed.
CREATE TABLE gateway.card_dispute_evidence (
    dispute_id UUID PRIMARY KEY REFERENCES gateway.card_dispute (dispute_id),
    body TEXT NOT NULL CHECK (length(body) BETWEEN 1 AND 5000 AND body = btrim(body) AND body !~ '[0-9]([ -]?[0-9]){12}'),
    submitted_at TIMESTAMPTZ NOT NULL
);

CREATE TRIGGER card_dispute_evidence_append_only BEFORE UPDATE OR DELETE ON gateway.card_dispute_evidence
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER card_dispute_evidence_no_truncate BEFORE TRUNCATE ON gateway.card_dispute_evidence
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- The merchant answers or accepts a dispute only before the network's deadline, and a dispute is lost for passing the
-- deadline only once it has passed: a loss too early would take away the merchant's chance to answer.
CREATE FUNCTION gateway.guard_card_dispute_event_timing() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    deadline TIMESTAMPTZ;
BEGIN
    SELECT respond_by INTO deadline FROM gateway.card_dispute WHERE dispute_id = NEW.dispute_id;

    IF NEW.reason IN ('EVIDENCE_SUBMITTED', 'DISPUTE_ACCEPTED') AND NEW.occurred_at >= deadline THEN
        RAISE EXCEPTION 'dispute % is answered or accepted at %, but its deadline was %', NEW.dispute_id, NEW.occurred_at, deadline
            USING ERRCODE = 'DP004';
    END IF;

    IF NEW.reason = 'DEADLINE_PASSED' AND NEW.occurred_at < deadline THEN
        RAISE EXCEPTION 'dispute % is lost for passing its deadline at %, but the deadline is %', NEW.dispute_id, NEW.occurred_at, deadline
            USING ERRCODE = 'DP004';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER card_dispute_event_timing
    BEFORE INSERT ON gateway.card_dispute_event
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_card_dispute_event_timing();

-- At commit, a dispute agrees with its history: its status is where the history ends, its answer is there exactly when the
-- history says the merchant answered (and is dated as that step is), and its ruling time is there exactly when the history
-- says the network ruled.
CREATE FUNCTION gateway.check_card_dispute_agrees_with_history(the_dispute UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    current_dispute RECORD;
    last_status TEXT;
    answered_at TIMESTAMPTZ;
    evidence_at TIMESTAMPTZ;
    ruled BOOLEAN;
BEGIN
    SELECT status, decided_at INTO current_dispute FROM gateway.card_dispute WHERE dispute_id = the_dispute;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT to_status INTO last_status
      FROM gateway.card_dispute_event
     WHERE dispute_id = the_dispute
     ORDER BY sequence DESC
     LIMIT 1;

    IF last_status IS DISTINCT FROM current_dispute.status THEN
        RAISE EXCEPTION 'dispute % is % but its history ends at %', the_dispute, current_dispute.status, last_status
            USING ERRCODE = 'DP001';
    END IF;

    SELECT occurred_at INTO answered_at FROM gateway.card_dispute_event WHERE dispute_id = the_dispute AND reason = 'EVIDENCE_SUBMITTED';
    SELECT submitted_at INTO evidence_at FROM gateway.card_dispute_evidence WHERE dispute_id = the_dispute;
    IF answered_at IS DISTINCT FROM evidence_at THEN
        RAISE EXCEPTION 'dispute % was answered at % by its history, but its evidence is dated %', the_dispute, answered_at, evidence_at
            USING ERRCODE = 'DP001';
    END IF;

    ruled := EXISTS (
        SELECT 1 FROM gateway.card_dispute_event
         WHERE dispute_id = the_dispute AND reason IN ('NETWORK_RULED_FOR_MERCHANT', 'NETWORK_RULED_AGAINST_MERCHANT'));
    IF ruled <> (current_dispute.decided_at IS NOT NULL) THEN
        RAISE EXCEPTION 'dispute % has a ruling time only if its history says the network ruled', the_dispute
            USING ERRCODE = 'DP001';
    END IF;
END $$;

CREATE OR REPLACE FUNCTION gateway.assert_card_dispute_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM gateway.check_card_dispute_agrees_with_history(NEW.dispute_id);
    RETURN NULL;
END $$;

-- It now checks every change to a dispute, not only a new one.
DROP TRIGGER card_dispute_matches_history ON gateway.card_dispute;
CREATE CONSTRAINT TRIGGER card_dispute_matches_history
    AFTER INSERT OR UPDATE ON gateway.card_dispute
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_card_dispute_matches_history();

-- The same check when a step or an answer is recorded, so one recorded without the dispute moving with it is caught too.
CREATE FUNCTION gateway.assert_card_dispute_part_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM gateway.check_card_dispute_agrees_with_history(NEW.dispute_id);
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER card_dispute_event_matches_status
    AFTER INSERT ON gateway.card_dispute_event
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_card_dispute_part_matches_history();

CREATE CONSTRAINT TRIGGER card_dispute_evidence_matches_history
    AFTER INSERT ON gateway.card_dispute_evidence
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_card_dispute_part_matches_history();

-- What a dispute is never changes, a dispute that has ended never changes at all, and each change raises the version by one.
CREATE OR REPLACE FUNCTION gateway.guard_card_dispute() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.dispute_id <> OLD.dispute_id OR NEW.order_id <> OLD.order_id OR NEW.attempt_id <> OLD.attempt_id
       OR NEW.client_id <> OLD.client_id OR NEW.network_case_id <> OLD.network_case_id
       OR NEW.amount_asset_key <> OLD.amount_asset_key OR NEW.amount <> OLD.amount OR NEW.reason <> OLD.reason
       OR NEW.opened_at <> OLD.opened_at OR NEW.respond_by <> OLD.respond_by OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION 'what a dispute is never changes' USING ERRCODE = 'DP002';
    END IF;

    IF EXISTS (SELECT 1 FROM gateway.card_dispute_status WHERE status = OLD.status AND is_terminal) THEN
        RAISE EXCEPTION 'dispute % is % and has ended: it never changes again', OLD.dispute_id, OLD.status USING ERRCODE = 'DP002';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'dispute % changed without raising its version by one', OLD.dispute_id USING ERRCODE = 'DP002';
    END IF;

    RETURN NEW;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('026_card_dispute_outcomes');

COMMIT;
