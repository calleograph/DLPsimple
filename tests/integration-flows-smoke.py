"""Exercise SMTP, Syslog, Ollama and S3 flows on a disposable empty DLPsimple instance."""
from argparse import Namespace
import datetime as dt
import hashlib
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import uuid

root = Path(sys.argv[1])
api_module = runpy.run_path(str(Path(__file__).with_name('server-smoke.py')))
config = Namespace(origin='https://dlp.test', ca=str(root/'state'/'tls-ca.pem'),
                  connect_to='dlp.test:443:127.0.0.1:'+ (root/'port').read_text().strip())

with tempfile.TemporaryDirectory() as work:
    call = api_module['Api'](config, work).call
    password = 'Synthetic isolated external flows test 52'
    user = call('POST', '/setup', data={'token':(root/'state'/'secrets'/'bootstrap_token').read_text().strip(),
        'organization':'Synthetic integration fixture', 'username':'flow-owner', 'password':password})
    call('POST','/login',actor='owner',data={'username':user['username'],'password':password,
        'code':api_module['code'](user['totpSecret'])})
    targets = {
        'smtp': {'endpoint':'smtp://audit-fixture:9587','scope':'dlp@example.test','target':'ib@example.test'},
        'syslog': {'endpoint':'tls://audit-fixture:9651'},
        'ollama': {'endpoint':'https://audit-fixture:9443','target':'synthetic-audit'},
        's3': {'endpoint':'https://object-fixture:9000','scope':'sample-evidence',
               'username':'dlp-fixture-only','password':'synthetic-bucket-passphrase'},
    }
    connectors = {kind:call('POST','/integrations',actor='owner',data=dict(name='Trial '+kind, kind=kind, **target))['id']
                  for kind,target in targets.items()}
    for kind,key in connectors.items():
        tested = call('POST', f'/integrations/{key}/test',actor='owner')
        assert tested['status'] == 'ok', (kind,tested)
    call('POST','/policies',actor='owner',data={'enabled':True,'categories':['corporate'],'applications':[],
        'description':'Synthetic support portal activity','contentFields':[]})
    src = call('POST','/sources',actor='owner',data={'name':'Синтетический обработчик','kind':'corporate'})
    call('POST','/rules',actor='owner',data={'label':'Поступление операции','category':'corporate','field':'action',
        'mode':'equals','pattern':'approved-operation','severity':'medium','conditions':[]})
    event_id = str(uuid.uuid4())
    event = {'id':event_id, 'category':'corporate','source':'approved-app','action':'approved-operation','result':'done',
             'occurredAt':dt.datetime.now(dt.timezone.utc).isoformat(),'context':{}}
    assert call('POST','/device/events',key=src['deviceToken'],data={'events':[event]})['accepted'] == 1
    incidents = call('GET','/incidents',actor='owner')
    incident = next(row for row in incidents if row['eventId'] == event_id)
    for kind in ('smtp','syslog'):
        call('POST',f"/incidents/{incident['id']}/delivery",actor='owner',status=204,
             data={'integrationId':connectors[kind],'kind':kind})
    c = call('POST','/cases',actor='owner',status=201,data={'title':'Синтетическое дело для теста связи',
               'basis':'Проверка стенда','severity':'medium','description':'Тест архивного хранилища и локального анализа.'})
    case = '/cases/' + c['id']
    call('POST',case+'/events',actor='owner',data={'eventId':event_id},status=204)
    fixture = Path(work)/'операция.txt'
    content = b'Synthetic approved material. Successful store and return.'
    fixture.write_bytes(content)
    material = call('POST',case+'/materials',actor='owner',status=201,upload=(fixture,event_id))
    path = case+'/materials/'+material['id']
    analysis = call('POST',path+'/analysis',actor='owner',data={'integrationId':connectors['ollama']})
    assert 'Синтетический вывод' in analysis['draft'] and analysis['model']=='synthetic-audit'
    assert json.loads((root/'capture'/'model.log').read_text().splitlines()[-1])['matches']
    call('POST',path+'/s3-copy',actor='owner',status=204,data={'integrationId':connectors['s3']})
    assert call('GET',path+'/s3-copy',actor='owner',binary=True) == content
    call('DELETE','/integrations/'+connectors['s3'],actor='owner',status=409)
    registry = call('GET','/integrations',actor='owner')
    assert all(row['status']=='ok' and row['flowStatus']=='ok' and row['flowAt'] for row in registry)
    assert incident['id'].encode() in (root/'capture'/'smtp.log').read_bytes() or b'ib@example.test' in (root/'capture'/'smtp.log').read_bytes()
    syslog = (root/'capture'/'syslog.log').read_text().splitlines()[-1]
    assert 'DLP-INCIDENT' in syslog and incident['id'] in syslog and event_id in syslog
    assert 'DLP-INCIDENT CEF:0|DLPsimple|DLPsimple|' in syslog and 'cs1=' + incident['id'] in syslog and 'cs2=' + event_id in syslog
    assert event['action'] not in syslog and 'approved-app' not in syslog
    object_ip = (root/'object-ip').read_text().strip()
    url = f'https://object-fixture:9000/sample-evidence/dlpsimple/evidence/{c["id"]}/{material["id"]}.bin'
    object_bytes = subprocess.run(['curl','-LfSs','--noproxy','*','--cacert',str(root/'ca.pem'),
        '--connect-to','object-fixture:9000:'+object_ip+':9000','--aws-sigv4','aws:amz:us-east-1:s3',
        '-u','dlp-fixture-only:synthetic-bucket-passphrase',url],capture_output=True,check=True).stdout
    assert len(object_bytes)==len(content)+29 and content not in object_bytes
    bad_object = bytearray(object_bytes)
    bad_object[-1] ^= 0x23
    subprocess.run(['curl','-LfSs','--noproxy','*','--cacert',str(root/'ca.pem'),
        '--connect-to','object-fixture:9000:'+object_ip+':9000','--aws-sigv4','aws:amz:us-east-1:s3',
        '-u','dlp-fixture-only:synthetic-bucket-passphrase','-X','PUT','--data-binary','@-',url],
        input=bad_object,capture_output=True,check=True)
    call('GET',path+'/s3-copy',actor='owner',status=409)
    assert call('GET',path,actor='owner',binary=True) == content
    print('SMTP STARTTLS delivered, TLS syslog parsed, HTTPS Ollama fixture responded and S3 retained encrypted verified bytes; tamper rejected.')
