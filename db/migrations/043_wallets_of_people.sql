-- Every wallet belongs to a person who signed up for it (wallet, step 2). Before people could sign up, one press in the app opened a test
-- wallet for nobody. Those stay in the books with the test money in them, but nobody can open one any more, and no money moves in it. One
-- transaction; records itself in ops.schema_migration.

BEGIN;

-- What connected an app to such a wallet. Whoever signs in has a session in wallet.holder_session.
DROP TABLE wallet.session;
DROP FUNCTION wallet.guard_session();

-- Only such a wallet had a name of its own, which the gateway had made up. What is known about a person is in wallet.holder and
-- wallet.person_check, apart from the wallet, whose movements stay for ever.
ALTER TABLE wallet.wallet DROP COLUMN holder_name;

-- A new wallet comes with its person. Looked at when the transaction ends, because the wallet is written first.
CREATE FUNCTION wallet.assert_wallet_is_somebodys() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM wallet.holder WHERE wallet_id = NEW.wallet_id) THEN
        RAISE EXCEPTION 'wallet % was opened for nobody', NEW.wallet_id USING ERRCODE = 'WA009';
    END IF;

    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER wallet_is_somebodys AFTER INSERT ON wallet.wallet
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION wallet.assert_wallet_is_somebodys();

-- Money moves only while the person's papers are approved, their visa runs, and nobody froze the wallet: so not in a wallet that is
-- nobody's. The person's row is locked, so that a freeze or a decision that comes at the same moment is either seen here or waits until this
-- movement is done.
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

    IF NOT EXISTS (
        SELECT FROM wallet.person_check
        WHERE wallet_id = NEW.wallet_id AND status = 'APPROVED' AND visa_until >= wallet.day_in_india(NEW.occurred_at)) THEN
        RAISE EXCEPTION 'wallet %: the papers of its owner let no money move', NEW.wallet_id USING ERRCODE = 'WA007';
    END IF;

    RETURN NEW;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('043_wallets_of_people');

COMMIT;
