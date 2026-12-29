-- The papers of people with a wallet, what staff decide about them, and freezing (wallet, step 2). One transaction; records itself in
-- ops.schema_migration.
--
-- The verification company holds the passport and the visa. The gateway keeps its reference, a masked form of both numbers, and what staff
-- compare the papers with. The database refuses any other form, so that a whole number can never be stored here by mistake. person_name,
-- nationality, visa_until and person_reference are personal data, and findings are for staff only.

BEGIN;

-- Every change to a person raises row_version, so that two changes made from the same copy cannot both be saved. sign_outs says how often
-- everybody who was signed in to the wallet has been signed out at once: a session that was opened before the last time no longer works.
ALTER TABLE wallet.holder
    ADD COLUMN frozen_by_holder_at TIMESTAMPTZ,
    ADD COLUMN frozen_by_staff_at TIMESTAMPTZ,
    ADD COLUMN sign_outs INTEGER NOT NULL DEFAULT 0 CHECK (sign_outs >= 0),
    ADD COLUMN row_version INTEGER NOT NULL DEFAULT 1 CHECK (row_version >= 1);
CREATE INDEX ix_holder_signed_up ON wallet.holder (signed_up_at DESC);

CREATE OR REPLACE FUNCTION wallet.guard_holder() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.wallet_id, NEW.signed_up_at) IS DISTINCT FROM (OLD.wallet_id, OLD.signed_up_at) THEN
        RAISE EXCEPTION 'wallet % stays with the person who signed up for it', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'the person with wallet % was changed by somebody else in the meantime', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.frozen_by_holder_at <> OLD.frozen_by_holder_at OR NEW.frozen_by_staff_at <> OLD.frozen_by_staff_at THEN
        RAISE EXCEPTION 'wallet %: a freeze keeps the time it was made at', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.sign_outs < OLD.sign_outs
       OR (NEW.sign_outs = OLD.sign_outs
           AND ((OLD.frozen_by_holder_at IS NULL AND NEW.frozen_by_holder_at IS NOT NULL)
                OR (OLD.frozen_by_staff_at IS NULL AND NEW.frozen_by_staff_at IS NOT NULL))) THEN
        RAISE EXCEPTION 'wallet %: a freeze signs everybody out', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    RETURN NEW;
END $$;

-- A visa ends when its last day does in India, which has one time zone and no summer time.
CREATE FUNCTION wallet.day_in_india(at TIMESTAMPTZ) RETURNS DATE LANGUAGE sql IMMUTABLE AS $$
    SELECT (at AT TIME ZONE 'UTC' + INTERVAL '5 hours 30 minutes')::DATE $$;

CREATE TABLE wallet.person_check (
    check_id UUID PRIMARY KEY,
    -- The order they were sent in, also between two sent at the same instant. A person's last papers are the ones that count.
    check_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    wallet_id UUID NOT NULL REFERENCES wallet.holder (wallet_id),
    status TEXT NOT NULL CHECK (status IN ('UNDER_REVIEW', 'APPROVED', 'REJECTED', 'REVOKED', 'REPLACED')),
    passport TEXT NOT NULL CHECK (passport ~ '^XXXX[0-9A-Z]{4}$'),
    visa TEXT NOT NULL CHECK (visa ~ '^XXXX[0-9A-Z]{4}$'),
    provider TEXT NOT NULL CHECK (btrim(provider) <> '' AND length(provider) <= 64),
    reference TEXT NOT NULL CHECK (btrim(reference) <> '' AND length(reference) <= 128),
    person_reference TEXT NOT NULL CHECK (btrim(person_reference) <> '' AND length(person_reference) <= 128),
    person_name TEXT NOT NULL CHECK (btrim(person_name) <> '' AND length(person_name) <= 200),
    nationality TEXT NOT NULL CHECK (nationality ~ '^[A-Z]{3}$'),
    visa_until DATE NOT NULL,
    findings TEXT[] NOT NULL CHECK (findings <@ ARRAY['HOLDS_PUBLIC_OFFICE', 'PASSPORT_REPORTED_LOST', 'ON_SANCTIONS_LIST']),
    sent_at TIMESTAMPTZ NOT NULL,
    since TIMESTAMPTZ NOT NULL,
    CONSTRAINT ck_person_check_times CHECK (since >= sent_at),
    -- Somebody on a sanctions list, or with a passport that was reported lost, can never be approved.
    CONSTRAINT ck_person_check_not_blocked CHECK (
        status IN ('UNDER_REVIEW', 'REJECTED') OR NOT findings && ARRAY['PASSPORT_REPORTED_LOST', 'ON_SANCTIONS_LIST'])
);
CREATE INDEX ix_person_check_wallet ON wallet.person_check (wallet_id, check_number DESC);
CREATE INDEX ix_person_check_waiting ON wallet.person_check (sent_at) WHERE status = 'UNDER_REVIEW';
-- A person sends others only when the last ones were refused, are over, or their approval was taken back.
CREATE UNIQUE INDEX uq_person_check_open ON wallet.person_check (wallet_id) WHERE status IN ('UNDER_REVIEW', 'APPROVED');
-- One approved wallet per person.
CREATE UNIQUE INDEX uq_person_check_person ON wallet.person_check (provider, person_reference) WHERE status = 'APPROVED';

-- Papers start by waiting for staff, always. After that only their status changes, and what was found is never edited.
CREATE FUNCTION wallet.guard_person_check() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'UNDER_REVIEW' THEN
            RAISE EXCEPTION 'papers %: staff have to see them first', NEW.check_id USING ERRCODE = 'WA008';
        END IF;
        RETURN NEW;
    END IF;

    IF (NEW.check_id, NEW.check_number, NEW.wallet_id, NEW.passport, NEW.visa, NEW.provider, NEW.reference, NEW.person_reference,
        NEW.person_name, NEW.nationality, NEW.visa_until, NEW.findings, NEW.sent_at)
       IS DISTINCT FROM
       (OLD.check_id, OLD.check_number, OLD.wallet_id, OLD.passport, OLD.visa, OLD.provider, OLD.reference, OLD.person_reference,
        OLD.person_name, OLD.nationality, OLD.visa_until, OLD.findings, OLD.sent_at) THEN
        RAISE EXCEPTION 'papers %: only their status can change', OLD.check_id USING ERRCODE = 'WA008';
    END IF;

    IF (OLD.status, NEW.status) NOT IN
       (('UNDER_REVIEW', 'APPROVED'), ('UNDER_REVIEW', 'REJECTED'), ('APPROVED', 'REVOKED'), ('APPROVED', 'REPLACED')) THEN
        RAISE EXCEPTION 'papers % cannot go from % to %', OLD.check_id, OLD.status, NEW.status USING ERRCODE = 'WA008';
    END IF;

    -- What decides whether money moves changes only between two movements of this wallet, never during one: see guard_whose_money_moves.
    PERFORM FROM wallet.holder WHERE wallet_id = NEW.wallet_id FOR NO KEY UPDATE;

    IF NEW.status = 'APPROVED' AND wallet.day_in_india(NEW.since) > NEW.visa_until THEN
        RAISE EXCEPTION 'papers %: the visa has ended', OLD.check_id USING ERRCODE = 'WA008';
    END IF;

    IF NEW.status = 'REPLACED' AND wallet.day_in_india(NEW.since) <= NEW.visa_until THEN
        RAISE EXCEPTION 'papers %: the visa has not ended', OLD.check_id USING ERRCODE = 'WA008';
    END IF;

    IF NEW.status = 'APPROVED' AND EXISTS (
        SELECT FROM wallet.person_check
        WHERE wallet_id = NEW.wallet_id AND status IN ('REVOKED', 'REPLACED')
          AND (provider, person_reference) <> (NEW.provider, NEW.person_reference)) THEN
        RAISE EXCEPTION 'papers %: wallet % was approved for somebody else before', OLD.check_id, OLD.wallet_id USING ERRCODE = 'WA008';
    END IF;

    RETURN NEW;
END $$;
CREATE TRIGGER person_check_guard BEFORE INSERT OR UPDATE ON wallet.person_check
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_person_check();

-- What people with a wallet did, and what staff did about them. It stays when what is known about a person has to go. So it belongs to the
-- wallet and not to the person, names no papers that must be there, and has no name, address or number in it.
CREATE TABLE wallet.holder_action (
    wallet_id UUID NOT NULL REFERENCES wallet.wallet (wallet_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    action TEXT NOT NULL,
    -- Who of the staff did it; empty when the person did it.
    reviewer TEXT CHECK (btrim(reviewer) <> ''),
    reason TEXT CHECK (btrim(reason) <> '' AND length(reason) <= 2000),
    check_id UUID,
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (wallet_id, sequence),
    -- Staff always say why. The person never has to.
    CONSTRAINT ck_holder_action_reason CHECK ((reviewer IS NULL) = (reason IS NULL)),
    CONSTRAINT ck_holder_action_who CHECK (CASE
        WHEN action IN ('SIGNED_UP', 'PAPERS_NOT_ACCEPTED') THEN reviewer IS NULL AND check_id IS NULL
        WHEN action = 'PAPERS_SENT' THEN reviewer IS NULL AND check_id IS NOT NULL
        WHEN action IN ('PAPERS_APPROVED', 'PAPERS_REJECTED', 'APPROVAL_REVOKED') THEN reviewer IS NOT NULL AND check_id IS NOT NULL
        WHEN action IN ('FROZEN', 'FREEZE_LIFTED') THEN check_id IS NULL
        ELSE FALSE END)
);

-- Whoever signed up before there was a history did at least that.
INSERT INTO wallet.holder_action (wallet_id, sequence, action, occurred_at)
SELECT wallet_id, 1, 'SIGNED_UP', signed_up_at FROM wallet.holder;

-- No decision without the name of whoever made it, and why. Looked at when the transaction ends, because it writes both.
CREATE FUNCTION wallet.assert_decision_is_on_record() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM wallet.holder_action
        WHERE wallet_id = NEW.wallet_id AND check_id = NEW.check_id AND occurred_at = NEW.since
          AND action = CASE NEW.status
              WHEN 'APPROVED' THEN 'PAPERS_APPROVED' WHEN 'REJECTED' THEN 'PAPERS_REJECTED' WHEN 'REVOKED' THEN 'APPROVAL_REVOKED' END) THEN
        RAISE EXCEPTION 'papers %: nobody is on record for them being %', NEW.check_id, NEW.status USING ERRCODE = 'WA008';
    END IF;

    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER person_check_decision_is_on_record AFTER UPDATE ON wallet.person_check
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.status IN ('APPROVED', 'REJECTED', 'REVOKED')) EXECUTE FUNCTION wallet.assert_decision_is_on_record();

-- Money moves only while the person's papers are approved, their visa runs, and nobody froze the wallet. The person's row is locked, so that
-- a freeze or a decision that comes at the same moment is either seen here or waits until this movement is done. A wallet that was opened
-- without signing up has nobody whose papers could be asked for.
CREATE FUNCTION wallet.guard_whose_money_moves() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    is_frozen BOOLEAN;
BEGIN
    SELECT frozen_by_holder_at IS NOT NULL OR frozen_by_staff_at IS NOT NULL INTO is_frozen
    FROM wallet.holder WHERE wallet_id = NEW.wallet_id FOR SHARE;
    IF NOT FOUND THEN
        RETURN NEW;
    END IF;

    IF is_frozen THEN
        RAISE EXCEPTION 'wallet % is frozen', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    IF NOT EXISTS (
        SELECT FROM wallet.person_check
        WHERE wallet_id = NEW.wallet_id AND status = 'APPROVED' AND visa_until >= wallet.day_in_india(NEW.occurred_at)) THEN
        RAISE EXCEPTION 'wallet %: the papers of its owner let no money move', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    RETURN NEW;
END $$;
CREATE TRIGGER movement_is_allowed BEFORE INSERT ON wallet.movement
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_whose_money_moves();

CREATE TRIGGER person_check_no_delete BEFORE DELETE ON wallet.person_check
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER person_check_no_truncate BEFORE TRUNCATE ON wallet.person_check
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_action_append_only BEFORE UPDATE OR DELETE ON wallet.holder_action
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_action_no_truncate BEFORE TRUNCATE ON wallet.holder_action
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('042_wallet_people');

COMMIT;
