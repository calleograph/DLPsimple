-- Run with psql in a disposable PostgreSQL 17 database. No application data required.
\set ON_ERROR_STOP on
BEGIN;
CREATE TEMP TABLE audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT now(),
    actor text NOT NULL, action text NOT NULL, target text NOT NULL
) ON COMMIT DROP;
CREATE INDEX audit_time ON audit(occurred_at DESC);
INSERT INTO audit(actor,action,target)
SELECT 'demo', CASE WHEN i%10000=0 THEN 'export_diagnostics' ELSE 'view_case' END, 'demo'
FROM generate_series(1,300000) i;
ANALYZE audit;

-- Administration.AuditLog, first page for a rare action.
PREPARE audit_trial(text,text,bigint,int) AS
SELECT coalesce(jsonb_agg(x ORDER BY id DESC),'[]')::text FROM (
    SELECT id,jsonb_build_object('id',id,'occurredAt',occurred_at,'actor',actor,'action',action,'target',target) x
    FROM audit WHERE ($1='' OR strpos(lower(actor),lower($1))>0 OR strpos(lower(target),lower($1))>0)
      AND ($2='' OR action=$2) AND ($3::bigint IS NULL OR id<$3) ORDER BY id DESC LIMIT $4
) a;
EXPLAIN (ANALYZE, BUFFERS) EXECUTE audit_trial('','export_diagnostics',NULL,300);
CREATE INDEX audit_action_id ON audit(action,id DESC);
ANALYZE audit;
EXPLAIN (ANALYZE, BUFFERS) EXECUTE audit_trial('','export_diagnostics',NULL,300);
DEALLOCATE audit_trial;
ROLLBACK;
