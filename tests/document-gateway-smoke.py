#!/usr/bin/env python3
import argparse
from datetime import datetime, timezone, timedelta
from hashlib import sha256
from pathlib import Path
import importlib.util
import json
import subprocess
import tempfile
import uuid


spec=importlib.util.spec_from_file_location('server_smoke', Path(__file__).with_name('server-smoke.py'))
test=importlib.util.module_from_spec(spec)
spec.loader.exec_module(test)


def smoke(config, scratch):
    call=test.Api(config, scratch).call
    auth=dict(line.split('=',1) for line in Path(config.s3_credentials).read_text().splitlines() if line)
    def s3(path, method='GET'):
        args=['curl','-sS','--noproxy','*','--max-time','10','--write-out','\n%{http_code}',
             '--cacert',config.s3_ca,
             '--aws-sigv4','aws:amz:us-east-1:s3','--user',auth['AWS_ACCESS_KEY_ID']+':'+auth['AWS_SECRET_ACCESS_KEY'],
             '-X',method,config.s3_origin.rstrip('/')+'/'+path]
        if config.s3_connect_to:
            args[1:1]=['--connect-to',config.s3_connect_to]
        response=subprocess.check_output(args)
        content,_,code=response.rpartition(b'\n')
        return int(code),content

    assert call('GET','/healthz')=={'status':'ok'}
    assert call('GET','/session')['setupRequired'], 'use a disposable DLPsimple instance'
    password='Synthetic file lab password 7853'
    owner=call('POST','/setup',data={'token':Path(config.bootstrap).read_text().strip(),
              'organization':'DLPsimple isolated document gateway','username':'evidence-owner','password':password})
    call('POST','/login',actor='owner',data=dict(username=owner['username'],password=password,code=test.code(owner['totpSecret'])))
    bucket=auth['S3_BUCKET']
    result,_=s3(bucket,'HEAD')
    if result == 404:
        assert s3(bucket,'PUT')[0] in (200, 201)
    else:
        assert result==200,result
    destination=call('POST','/integrations',actor='owner',data=dict(name='Corporate documents lab',kind='s3',
        endpoint=config.s3_origin,username=auth['AWS_ACCESS_KEY_ID'],password=auth['AWS_SECRET_ACCESS_KEY'],
        scope=bucket))['id']
    call('POST','/policies',actor='owner',data=dict(enabled=True,categories=['file'],applications=[],
        description='Approved corporate document gateway.'))
    source=call('POST','/sources',actor='owner',data=dict(kind='document-gateway',name='Managed document upload',
        destinationId=destination))
    assert source['deviceId']
    input_key=source['deviceToken']
    other=call('POST','/sources',actor='owner',data=dict(kind='corporate',name='Other lab connector'))
    planned={}

    def operation(label,text,status,decision,media='text/plain'):
        identifier=str(uuid.uuid4())
        planned[label]=(identifier,text,status,decision,media)
        response=call('PUT','/device/documents/'+identifier,key=input_key,status=status,
            headers={'Content-Type':media},raw=text)
        assert response['decision']==decision and response['operationId']==identifier,response
        check=s3(bucket+'/dlpsimple/documents/'+source['deviceId']+'/'+identifier)
        if decision=='transferred':
            assert check==(200,text), (label,check[0])
        else:
            assert check[0]==404, (label,check[0])
        return response

    def rule(label,field,mode,pattern,effect='detect'):
        return call('POST','/rules',actor='owner',data=dict(label=label,field=field,mode=mode,pattern=pattern,
                      category='file',severity='high',effect=effect))['id']

    no_rules=str(uuid.uuid4())
    call('PUT','/device/documents/'+no_rules,key=input_key,status=409,headers={'Content-Type':'text/plain'},raw=b'no rule')
    call('PUT','/device/documents/'+no_rules,key=other['deviceToken'],status=403,headers={'Content-Type':'text/plain'},raw=b'unauthorized')
    forged=call('POST','/device/events',key=input_key,data={'events':[dict(id=str(uuid.uuid4()),occurredAt=datetime.now(timezone.utc).isoformat(),
        category='file',source='document-gateway',action='document-transferred',result='transferred')]})
    assert forged['discarded']==1
    fingerprint=b'Exact protected quotation for synthetic testing.\n'
    rule('Отпечаток утверждённого документа','sha256','equals',sha256(fingerprint).hexdigest(),'block')
    rule('Синтетический идентификатор сотрудника','documentText','regex',r'EMP-SYN-[0-9]{6}', 'block')
    rule('Метка внутренней переписки','documentText','dictionary','internal-fixture\ntraining-marker')
    blocked=operation('exact',fingerprint,403,'blocked')
    person=operation('regex',b'Fixture record EMP-SYN-073424\n',403,'blocked')
    detect=operation('dictionary',b'A nonsecret internal-fixture training-marker memo\n',201,'transferred')
    sent=operation('allowed-change',fingerprint+b'Changed; no exact SHA-256 match.\n',201,'transferred')
    invalid=operation('unscannable',b'%PDF-test mislabeled',422,'unscannable','application/pdf')
    for label in ['exact','dictionary']:
        identifier,text,status,decision,media=planned[label]
        replay=call('PUT','/device/documents/'+identifier,key=input_key,status=200 if status==201 else status,
                    headers={'Content-Type':media},raw=text)
        assert replay['decision']==decision and replay['repeated'],replay
        call('PUT','/device/documents/'+identifier,key=input_key,status=409,headers={'Content-Type':media},raw=text+b'changed')
    incidents=call('GET','/incidents',actor='owner')
    expected={planned[key][0] for key in ('exact','regex','dictionary')}
    assert expected <= {row['eventId'] for row in incidents},incidents
    events=call('GET',test.params('/events',deviceId=source['deviceId'],category='file'),actor='owner')
    assert len(events)==7 and all('documentText' not in e['context'] and e['account'] is None for e in events),events
    case=call('POST','/cases',actor='owner',status=201,data=dict(title='Проверка предотвращения передачи файлов',
        severity='medium',description='Шлюз DLPsimple передаёт документы в реальное хранилище SeaweedFS через согласованный S3-канал.',
        basis='Синтетические материалы стенда. Проверены исход DLP и наличие объекта в целевой системе.',
        **{'from':(datetime.now(timezone.utc)-timedelta(days=1)).isoformat(),'to':datetime.now(timezone.utc).isoformat()}))
    path='/cases/'+case['id']
    for entry in events:
        call('POST',path+'/events',actor='owner',data={'eventId':entry['id']},status=204)
    call('PATCH',path,actor='owner',status=204,data=dict(status='review',
        findings='Шлюз отклонил документ с точным SHA-256 и документ с контрольным шаблоном. По их ключам хранилище вернуло 404. '
                 'Документ со словарным признаком поступил в хранилище и создал инцидент. Версия с другим SHA-256 поступила в хранилище.',
        limitations='Это проверка только согласованного S3-канала. Исход определяется на документном шлюзе и подтверждается независимым чтением из бакета. '
                    'Файлы, отправляемые другими способами, в область этого испытания не входят.'))
    artifacts=Path(config.output)
    artifacts.mkdir(exist_ok=True)
    for fmt in ('pdf','csv'):
        data=call('GET',path+'/report?format='+fmt+('&preset=management' if fmt=='pdf' else ''),actor='owner',binary=True)
        (artifacts/('DLPsimple-file-gateway.'+fmt)).write_bytes(data)
    (artifacts/'gateway-receipts.json').write_text(json.dumps({label: dict(operation=identifier,
        sha256=sha256(text).hexdigest(), decision=decision, http=status, destinationHttp=200 if decision=='transferred' else 404)
        for label,(identifier,text,status,decision,media) in planned.items()},ensure_ascii=False,indent=2)+'\n')
    print(f'Real S3 bucket: two prevented transfers confirmed absent; dictionary incident transferred; unrecoverable PDF absent; valid bytes retrieved; 7 events; case {case["id"]}')

if __name__ == '__main__':
    parser=argparse.ArgumentParser(description='Exercise DLPsimple against an isolated real S3 fixture.')
    parser.add_argument('--origin',required=True)
    parser.add_argument('--ca',required=True)
    parser.add_argument('--bootstrap',required=True)
    parser.add_argument('--connect-to')
    parser.add_argument('--s3-origin',required=True)
    parser.add_argument('--s3-ca',required=True)
    parser.add_argument('--s3-connect-to')
    parser.add_argument('--s3-credentials',required=True,help='Private fixture env file with AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY and S3_BUCKET')
    parser.add_argument('--output',required=True)
    with tempfile.TemporaryDirectory(prefix='dlpsimple-file-gateway-check-') as scratch:
        smoke(parser.parse_args(), scratch)
