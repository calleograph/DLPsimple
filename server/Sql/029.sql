ALTER TABLE devices ADD COLUMN host_domain text NOT NULL DEFAULT '',
    ADD COLUMN ip_addresses jsonb NOT NULL DEFAULT '[]'::jsonb,
    ADD COLUMN active_account text NOT NULL DEFAULT '';

ALTER TABLE content_rules ADD COLUMN builtin boolean NOT NULL DEFAULT false;

INSERT INTO content_rules(id,label,category,field,mode,pattern,conditions,enabled,severity,effect,builtin) VALUES
('10000000-0000-4000-8000-000000000001','Секрет в буфере ИИ-клиента','ai','action','equals','secret-detected','[]'::jsonb,true,'high','detect',true),
('10000000-0000-4000-8000-000000000002','Журнал безопасности Windows очищен','administration','action','equals','audit-log-cleared','[]'::jsonb,true,'critical','detect',true),
('10000000-0000-4000-8000-000000000003','Участник добавлен в группу администраторов','administration','action','equals','group-member-added','[{"field":"groupSid","mode":"regex","pattern":"-(512|544)$"}]'::jsonb,true,'critical','detect',true),
('10000000-0000-4000-8000-000000000004','Подозрительная команда PowerShell','powershell','action','equals','script-block-processed','[{"field":"scriptText","mode":"regex","pattern":"(?i)(downloadstring|invoke-expression|(^|[^a-z])iex([^a-z]|$)|frombase64string|net[.]webclient|encodedcommand|mimikatz|sekurlsa)"}]'::jsonb,true,'high','detect',true),
('10000000-0000-4000-8000-000000000005','Передача документа остановлена шлюзом','file','result','equals','blocked','[]'::jsonb,true,'critical','detect',true),
('10000000-0000-4000-8000-000000000006','Документ не удалось проверить','file','result','equals','unscannable','[]'::jsonb,true,'high','detect',true)
ON CONFLICT(id) DO NOTHING;
