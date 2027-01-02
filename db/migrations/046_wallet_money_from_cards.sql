-- Money gets into a wallet only when a card paid for it (wallet, step 3). One transaction; records itself in ops.schema_migration.
--
-- Until now the sandbox also added test money that came from nowhere, because no card could be used yet. What it added before stays where it
-- is. It can be spent, but it goes back to no card, because none paid for it.

BEGIN;

-- At commit, money that was added is what a card paid for. That it is as much, and in the wallet of whoever gave the card, is checked with the
-- top-up (wallet.check_books_of_top_up), and that no other top-up says the same by a constraint: a movement belongs to one.
CREATE FUNCTION wallet.assert_a_card_paid() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT FROM wallet.top_up WHERE movement_id = NEW.movement_id) THEN
        RAISE EXCEPTION 'movement % added money that no card paid for', NEW.movement_id USING ERRCODE = 'WA012';
    END IF;
    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER movement_is_paid_by_a_card
    AFTER INSERT ON wallet.movement
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.kind = 'MONEY_ADDED')
    EXECUTE FUNCTION wallet.assert_a_card_paid();

INSERT INTO ops.schema_migration (version) VALUES ('046_wallet_money_from_cards');

COMMIT;
