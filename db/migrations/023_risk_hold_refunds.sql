-- Risk rules (milestone M2), fourth part: an order held by the risk rules alone can be refunded by a reviewer at once, without the
-- freeze and report that a compliance rejection needs. The order moves from review straight to refund, and the reviewer's decision is
-- kept as REFUND_RISK_HOLD. The database refuses that decision for an order the compliance screening ever held or rejected for a
-- reason of its own (every reason not beginning RISK_), whatever the code does, so money held for compliance cannot leave this way.
-- One transaction; records itself in ops.schema_migration.

BEGIN;

INSERT INTO gateway.order_transition (from_status, to_status) VALUES ('COMPLIANCE_REVIEW', 'REFUND_PENDING');

ALTER TABLE gateway.review_action DROP CONSTRAINT review_action_action_check;
ALTER TABLE gateway.review_action ADD CONSTRAINT ck_review_action CHECK (
    action IN ('APPROVE', 'REJECT', 'FREEZE_AND_REPORT', 'RELEASE_FOR_REFUND', 'REFUND_RISK_HOLD'));

CREATE FUNCTION gateway.guard_risk_hold_refund() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    -- The order was held by the risk rules ...
    IF NOT EXISTS (
        SELECT 1 FROM gateway.compliance_decision d
         WHERE d.order_id = NEW.order_id AND d.outcome = 'MANUAL_REVIEW'
           AND EXISTS (SELECT 1 FROM jsonb_array_elements_text(d.reasons) AS r(reason) WHERE r.reason LIKE 'RISK\_%'))
    -- ... and never held or rejected for a reason of the screening's own.
       OR EXISTS (
        SELECT 1 FROM gateway.compliance_decision d
         WHERE d.order_id = NEW.order_id AND d.outcome IN ('MANUAL_REVIEW', 'REJECTED')
           AND EXISTS (SELECT 1 FROM jsonb_array_elements_text(d.reasons) AS r(reason) WHERE r.reason NOT LIKE 'RISK\_%')) THEN
        RAISE EXCEPTION 'order %: only a payment held by the risk rules alone is refunded without a report', NEW.order_id
            USING ERRCODE = 'RV001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER review_action_risk_hold_refund
    BEFORE INSERT ON gateway.review_action
    FOR EACH ROW WHEN (NEW.action = 'REFUND_RISK_HOLD')
    EXECUTE FUNCTION gateway.guard_risk_hold_refund();

INSERT INTO ops.schema_migration (version) VALUES ('023_risk_hold_refunds');

COMMIT;
