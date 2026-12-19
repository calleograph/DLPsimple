CREATE VIEW analytics_events WITH (security_barrier = true) AS
SELECT e.id,
       e.occurred_at,
       e.received_at,
       e.device_id,
       d.hostname,
       d.source_kind,
       e.category,
       e.source,
       e.action,
       e.result,
       e.account,
       e.account_name,
       e.session,
       e.subject_device_id,
       sd.hostname AS subject_hostname,
       e.configured_account,
       e.initiator_account,
       e.initiator_account_name,
       e.initiator_session,
       e.initiator_process_id,
       e.initiator_application,
       e.initiator_source
FROM events e
JOIN devices d ON d.id = e.device_id
LEFT JOIN devices sd ON sd.id = e.subject_device_id;
