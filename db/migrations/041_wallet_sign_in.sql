-- People sign up for a wallet and sign in to it (wallet, step 2): who has which wallet, the codes that are mailed to them, and their sessions
-- and sign-in log, kept like the merchants' (035). One transaction; records itself in ops.schema_migration.
--
-- Nothing here opens a wallet for someone who only reads the database: a ticket, a code and a session token are kept as SHA-256 (the code's
-- is made of the ticket as well, or a million tries would find it), and a password as its hash.

BEGIN;

-- What is known about a person is not kept with their wallet, whose movements stay for ever, but in wallet.holder. The name here is only the
-- made-up one of a test wallet that was opened with one press.
ALTER TABLE wallet.wallet ALTER COLUMN holder_name DROP NOT NULL;

-- Who signed up. Each person has one wallet and each wallet one person.
CREATE TABLE wallet.holder (
    wallet_id UUID PRIMARY KEY REFERENCES wallet.wallet (wallet_id),
    -- One way of writing it, so that nobody has two wallets for a capital letter.
    address TEXT NOT NULL UNIQUE CHECK (address ~ '^[^[:space:][:cntrl:]@A-Z]{1,64}@[a-z0-9.-]+$' AND length(address) <= 254),
    password_hash TEXT NOT NULL CHECK (password_hash ~ '^pbkdf2-sha256:[1-9][0-9]*:[A-Za-z0-9_-]{22}:[A-Za-z0-9_-]{43}$'),
    signed_up_at TIMESTAMPTZ NOT NULL
);

CREATE FUNCTION wallet.guard_holder() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.wallet_id, NEW.signed_up_at) IS DISTINCT FROM (OLD.wallet_id, OLD.signed_up_at) THEN
        RAISE EXCEPTION 'wallet % stays with the person who signed up for it', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER holder_guard BEFORE UPDATE ON wallet.holder
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_holder();

-- Codes that were mailed. They are only needed while they work: the gateway forgets them a day after, and with them the address of someone
-- who never finished signing up.
CREATE TABLE wallet.mailed_code (
    ticket_sha256 BYTEA PRIMARY KEY CHECK (octet_length(ticket_sha256) = 32),
    purpose TEXT NOT NULL,
    address TEXT NOT NULL CHECK (address ~ '^[^[:space:][:cntrl:]@A-Z]{1,64}@[a-z0-9.-]+$' AND length(address) <= 254),
    wallet_id UUID REFERENCES wallet.holder (wallet_id),
    password_hash TEXT CHECK (password_hash ~ '^pbkdf2-sha256:[1-9][0-9]*:[A-Za-z0-9_-]{22}:[A-Za-z0-9_-]{43}$'),
    code_sha256 BYTEA NOT NULL CHECK (octet_length(code_sha256) = 32),
    sent_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    wrong_tries INTEGER NOT NULL DEFAULT 0 CHECK (wrong_tries >= 0),
    -- When it was used, or was tried too often.
    closed_at TIMESTAMPTZ,
    -- Someone who signs up has no wallet yet and chose a password; someone who signs in has both already.
    CONSTRAINT ck_mailed_code_purpose CHECK (CASE purpose
        WHEN 'SIGN_UP' THEN wallet_id IS NULL AND password_hash IS NOT NULL
        WHEN 'SIGN_IN' THEN wallet_id IS NOT NULL AND password_hash IS NULL
        ELSE FALSE END),
    CONSTRAINT ck_mailed_code_times CHECK (expires_at > sent_at)
);
CREATE INDEX ix_mailed_code_address ON wallet.mailed_code (address, sent_at);
CREATE INDEX ix_mailed_code_expires ON wallet.mailed_code (expires_at);

-- A code works once: what no longer works never works again, and tries are not taken back.
CREATE FUNCTION wallet.guard_mailed_code() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.closed_at IS NOT NULL
       OR (NEW.ticket_sha256, NEW.purpose, NEW.address, NEW.wallet_id, NEW.password_hash, NEW.code_sha256, NEW.sent_at, NEW.expires_at)
          IS DISTINCT FROM
          (OLD.ticket_sha256, OLD.purpose, OLD.address, OLD.wallet_id, OLD.password_hash, OLD.code_sha256, OLD.sent_at, OLD.expires_at)
       OR NEW.wrong_tries < OLD.wrong_tries THEN
        RAISE EXCEPTION 'a mailed code can only be tried, and used once' USING ERRCODE = 'WA006';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER mailed_code_guard BEFORE UPDATE ON wallet.mailed_code
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_mailed_code();

-- Sign-in state, one row per wallet that someone tried to sign in to. A wrong password leads to no pause and is only counted, because anyone
-- on the internet can try one. There is no authenticator, so its last step stays 0.
CREATE TABLE wallet.holder_guard (
    wallet_id UUID PRIMARY KEY REFERENCES wallet.holder (wallet_id),
    failed_attempts INTEGER NOT NULL DEFAULT 0 CHECK (failed_attempts >= 0),
    locked_until TIMESTAMPTZ,
    last_totp_step BIGINT NOT NULL DEFAULT 0 CHECK (last_totp_step = 0),
    wrong_passwords INTEGER NOT NULL DEFAULT 0 CHECK (wrong_passwords >= 0)
);

CREATE TABLE wallet.holder_session (
    session_id UUID PRIMARY KEY,
    token_sha256 BYTEA NOT NULL UNIQUE CHECK (octet_length(token_sha256) = 32),
    wallet_id UUID NOT NULL REFERENCES wallet.holder (wallet_id),
    credential_fingerprint BYTEA NOT NULL CHECK (octet_length(credential_fingerprint) = 32),
    created_at TIMESTAMPTZ NOT NULL,
    last_seen_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    ended_at TIMESTAMPTZ,
    CONSTRAINT ck_holder_session_times CHECK (
        last_seen_at >= created_at AND expires_at > created_at AND (ended_at IS NULL OR ended_at >= created_at))
);
CREATE INDEX ix_holder_session_wallet ON wallet.holder_session (wallet_id, created_at DESC);

CREATE FUNCTION wallet.guard_holder_session() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.ended_at IS NOT NULL
       OR (NEW.session_id, NEW.token_sha256, NEW.wallet_id, NEW.credential_fingerprint, NEW.created_at, NEW.expires_at)
          IS DISTINCT FROM (OLD.session_id, OLD.token_sha256, OLD.wallet_id, OLD.credential_fingerprint, OLD.created_at, OLD.expires_at)
       OR NEW.last_seen_at < OLD.last_seen_at THEN
        RAISE EXCEPTION 'a session of a person with a wallet can only be used, then ended once' USING ERRCODE = 'WA005';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER holder_session_guard BEFORE UPDATE ON wallet.holder_session
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_holder_session();

-- Every sign-in, sign-out and pause, and every failure with the right password. Append-only.
CREATE TABLE wallet.holder_access_event (
    event_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    wallet_id UUID NOT NULL REFERENCES wallet.holder (wallet_id),
    kind TEXT NOT NULL CHECK (kind IN ('SIGNED_IN', 'SIGN_IN_FAILED', 'LOCKED_OUT', 'SIGN_IN_BLOCKED', 'SIGNED_OUT')),
    occurred_at TIMESTAMPTZ NOT NULL,
    session_id UUID REFERENCES wallet.holder_session (session_id),
    CONSTRAINT ck_holder_access_event_session CHECK ((kind IN ('SIGNED_IN', 'SIGNED_OUT')) = (session_id IS NOT NULL))
);
CREATE INDEX ix_holder_access_event_wallet ON wallet.holder_access_event (wallet_id, event_id DESC);

-- Nobody is forgotten by mistake. Deleting what is known about a person, when the rules for it are settled, will be a step of its own.
CREATE TRIGGER holder_no_delete BEFORE DELETE ON wallet.holder
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_no_truncate BEFORE TRUNCATE ON wallet.holder
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_session_no_delete BEFORE DELETE ON wallet.holder_session
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_session_no_truncate BEFORE TRUNCATE ON wallet.holder_session
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_access_event_append_only BEFORE UPDATE OR DELETE ON wallet.holder_access_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER holder_access_event_no_truncate BEFORE TRUNCATE ON wallet.holder_access_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('041_wallet_sign_in');

COMMIT;
