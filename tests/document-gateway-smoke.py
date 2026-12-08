#!/usr/bin/env python3
import argparse
from datetime import datetime, timezone, timedelta
from hashlib import sha256
from pathlib import Path
import importlib.util
from io import BytesIO
import json
import subprocess
import tempfile
import uuid
from xml.sax.saxutils import escape
from zipfile import ZipFile, ZIP_DEFLATED


spec=importlib.util.spec_from_file_location('server_smoke', Path(__file__).with_name('server-smoke.py'))
test=importlib.util.module_from_spec(spec)
spec.loader.exec_module(test)

DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
XLSX = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'
SHEET = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
OFFICE_REL = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
PACKAGE_REL = 'http://schemas.openxmlformats.org/package/2006/relationships'


def word_document(runs, extra=None):
    output = BytesIO()
    text = ''.join(f'<w:r><w:t xml:space="preserve">{escape(run)}</w:t></w:r>' for run in runs)
    with ZipFile(output, 'w', ZIP_DEFLATED) as archive:
        archive.writestr('[Content_Types].xml', '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
            f'<Override PartName="/word/document.xml" ContentType="{DOCX.replace(".document", ".document.main")}+xml"/></Types>')
        archive.writestr('_rels/.rels', '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
            '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" '
            'Target="word/document.xml"/></Relationships>')
        archive.writestr('word/document.xml', '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
            f'<w:body><w:p>{text}</w:p></w:body></w:document>')
        if extra:
            archive.writestr(*extra)
    return output.getvalue()


def workbook(sheets, shared='', external=False, header=''):
    output = BytesIO()
    types = {'/xl/workbook.xml': XLSX + '.main+xml'}
    links = []
    names = []
    with ZipFile(output, 'w', ZIP_DEFLATED) as archive:
        for index, (cells, state) in enumerate(sheets, 1):
            part = f'worksheets/sheet{index}.xml'
            types['/xl/' + part] = 'application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'
            links.append(f'<Relationship Id="rId{index}" Type="{OFFICE_REL}/worksheet" Target="{part}"/>')
            names.append(f'<sheet name="Sheet{index}" sheetId="{index}" state="{state}" r:id="rId{index}"/>')
            heading = f'<headerFooter><oddHeader>{escape(header)}</oddHeader></headerFooter>' if header else ''
            archive.writestr('xl/' + part, f'<worksheet xmlns="{SHEET}"><sheetData><row r="1">{cells}</row></sheetData>{heading}</worksheet>')
        if shared:
            types['/xl/sharedStrings.xml'] = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml'
            links.append(f'<Relationship Id="rIdStrings" Type="{OFFICE_REL}/sharedStrings" Target="sharedStrings.xml"/>')
            archive.writestr('xl/sharedStrings.xml', f'<sst xmlns="{SHEET}"><si>{shared}</si></sst>')
        if external:
            links.append(f'<Relationship Id="rIdExternal" Type="{OFFICE_REL}/externalLinkPath" '
                         'Target="https://example.invalid/fixture" TargetMode="External"/>')
        overrides = ''.join(f'<Override PartName="{part}" ContentType="{mime}"/>' for part, mime in types.items())
        archive.writestr('[Content_Types].xml', '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>' + overrides + '</Types>')
        archive.writestr('_rels/.rels', f'<Relationships xmlns="{PACKAGE_REL}">'
            f'<Relationship Id="rId1" Type="{OFFICE_REL}/officeDocument" Target="xl/workbook.xml"/></Relationships>')
        archive.writestr('xl/_rels/workbook.xml.rels', f'<Relationships xmlns="{PACKAGE_REL}">{"".join(links)}</Relationships>')
        archive.writestr('xl/workbook.xml', f'<workbook xmlns="{SHEET}" xmlns:r="{OFFICE_REL}"><sheets>{"".join(names)}</sheets></workbook>')
    return output.getvalue()


def smoke(config, scratch):
    call=test.Api(config, scratch).call
    auth=dict(line.split('=',1) for line in Path(config.s3_credentials).read_text().splitlines() if line)
    def s3(path, method='GET'):
        args=['curl','-sS','--noproxy','*','--max-time','10','--write-out','\n%{http_code}',
             '--cacert',config.s3_ca,
             '--aws-sigv4','aws:amz:us-east-1:s3','--user',auth['AWS_ACCESS_KEY_ID']+':'+auth['AWS_SECRET_ACCESS_KEY'],
             '-X',method,config.s3_origin.rstrip('/')+'/'+path]
        if method=='HEAD':
            args.insert(1,'--head')
        if config.s3_connect_to:
            args[1:1]=['--connect-to',config.s3_connect_to]
        response=subprocess.run(args,stdout=subprocess.PIPE)
        if response.returncode:
            raise RuntimeError(f'S3 fixture request failed with curl exit {response.returncode}')
        content,_,code=response.stdout.rpartition(b'\n')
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
    rule('Синтетический номер из реестра','documentText','regex',r'\b735205022\b','block')
    rule('Метка внутренней переписки','documentText','dictionary','internal-fixture\ntraining-marker')
    blocked=operation('exact',fingerprint,403,'blocked')
    person=operation('regex',b'Fixture record EMP-SYN-073424\n',403,'blocked')
    detect=operation('dictionary',b'A nonsecret internal-fixture training-marker memo\n',201,'transferred')
    sent=operation('allowed-change',fingerprint+b'Changed; no exact SHA-256 match.\n',201,'transferred')
    invalid=operation('unscannable',b'%PDF-test mislabeled',422,'unscannable','application/pdf')
    office = Path(config.office_directory) if config.office_directory else None
    split_runs = (office/'office-block.docx').read_bytes() if office else word_document(['Fixture ', 'EMP-', 'SYN-283719'])
    allowed_docx = (office/'office-copy.docx').read_bytes() if office else word_document(['Training ', 'internal-fixture ', 'memo'])
    operation('docx-split-runs',split_runs,403,'blocked',DOCX)
    operation('docx-allowed',allowed_docx,201,'transferred',DOCX)
    operation('docx-unsupported-part',word_document(['Training'],('word/embeddings/item.bin',b'fixture')),422,'unscannable',DOCX)
    operation('docx-external-part',word_document(['Training'],('word/_rels/document.xml.rels',b'<Relationships '
        b'xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship '
        b'Id="rId9" Type="https://example.invalid/type" Target="https://example.invalid/text" '
        b'TargetMode="External"/></Relationships>')),422,'unscannable',DOCX)
    operation('docx-mislabeled',b'not an OPC archive',422,'unscannable',DOCX)
    def office_workbook(name, fallback):
        path = office / f'office-{name}.xlsx' if office else None
        return path.read_bytes() if path and path.is_file() else fallback

    approved_cell = '<c r="A1" t="inlineStr"><is><t>Unrestricted internal-fixture lesson</t></is></c>'
    shared_marker = '<r><rPr><b/></rPr><t>EMP-</t></r><r><t>SYN-837201</t></r>'
    hidden = workbook([(approved_cell, 'visible'), ('<c r="A1" t="s"><v>0</v></c>', 'hidden')], shared_marker)
    allowed = workbook([(approved_cell, 'visible')])
    formula = workbook([('<c r="A1"><f>SUM(1,1)</f><v>2</v></c>', 'visible')])
    operation('xlsx-shared-hidden',office_workbook('block',hidden),403,'blocked',XLSX)
    operation('xlsx-allowed',office_workbook('copy',allowed),201,'transferred',XLSX)
    operation('xlsx-inline',workbook([(f'<c r="A1" t="inlineStr"><is>{shared_marker}</is></c>', 'visible')]),403,'blocked',XLSX)
    operation('xlsx-numeric',workbook([('<c r="A1" t="n"><v>735205022</v></c>', 'visible')]),403,'blocked',XLSX)
    escaped_marker = shared_marker.replace('EMP-', '_x0045_MP-')
    operation('xlsx-escaped',workbook([(f'<c r="A1" t="inlineStr"><is>{escaped_marker}</is></c>', 'visible')]),403,'blocked',XLSX)
    operation('xlsx-header',workbook([(approved_cell,'visible')],header='&LEMP-&Cpublic&L&BSYN-837201'),403,'blocked',XLSX)
    operation('xlsx-formula',office_workbook('formula',formula),422,'unscannable',XLSX)
    operation('xlsx-external',workbook([(approved_cell,'visible')],external=True),422,'unscannable',XLSX)
    operation('xlsx-shared-index',workbook([('<c r="A1" t="s"><v>8</v></c>','visible')],'<t>Nonsecret</t>'),422,'unscannable',XLSX)
    operation('xlsx-mislabeled',allowed_docx,422,'unscannable',XLSX)
    for label in ['exact','dictionary','docx-split-runs','docx-allowed','xlsx-shared-hidden','xlsx-allowed']:
        identifier,text,status,decision,media=planned[label]
        replay=call('PUT','/device/documents/'+identifier,key=input_key,status=200 if status==201 else status,
                    headers={'Content-Type':media},raw=text)
        assert replay['decision']==decision and replay['repeated'],replay
        call('PUT','/device/documents/'+identifier,key=input_key,status=409,headers={'Content-Type':media},raw=text+b'changed')
    incidents=call('GET','/incidents',actor='owner')
    expected={planned[key][0] for key in ('exact','regex','dictionary','docx-split-runs','docx-allowed',
              'xlsx-shared-hidden','xlsx-allowed','xlsx-inline','xlsx-numeric','xlsx-escaped','xlsx-header')}
    assert expected == {row['eventId'] for row in incidents},incidents
    events=call('GET',test.params('/events',deviceId=source['deviceId'],category='file'),actor='owner')
    assert len(events)==sum(2 if entry[3]=='transferred' else 1 for entry in planned.values())
    assert all('documentText' not in e['context'] and e['account'] is None for e in events),events
    primary = {event['id']: event for event in events}
    for identifier,_,_,decision,media in planned.values():
        assert primary[identifier]['context']['documentMedia'] == media
        assert primary[identifier]['result'] == ('pending' if decision == 'transferred' else decision)
    card=call('GET','/events/coverage/'+source['deviceId'],actor='owner')
    assert card['registration']['kind']=='document-gateway' and card['sources'][0]['count']==len(events),card
    case=call('POST','/cases',actor='owner',status=201,data=dict(title='Проверка предотвращения передачи файлов',
        severity='medium',description='Шлюз DLPsimple передаёт документы в реальное хранилище SeaweedFS через согласованный S3-канал.',
        basis='Синтетические материалы стенда. Проверены исход DLP и наличие объекта в целевой системе.',
        **{'from':(datetime.now(timezone.utc)-timedelta(days=1)).isoformat(),'to':datetime.now(timezone.utc).isoformat()}))
    path='/cases/'+case['id']
    for entry in events:
        call('POST',path+'/events',actor='owner',data={'eventId':entry['id']},status=204)
    call('PATCH',path,actor='owner',status=204,data=dict(status='review',
        findings='Шлюз остановил передачу по SHA-256 и по контрольным признакам в TXT, DOCX и XLSX. '
                 'Проверены форматные фрагменты текста, скрытый лист XLSX, внутренняя строка, колонтитул и числовая ячейка. '
                 'По запрещённым ключам хранилище вернуло 404. Три документа со словарным признаком доставлены и создали инциденты. '
                 'Исходные байты извлечены из бакета.',
        limitations='Это проверка только согласованного S3-канала. Исход определяется на документном шлюзе и подтверждается независимым чтением из бакета. '
                    'Файлы, отправляемые другими способами, в область этого испытания не входят.'))
    artifacts=Path(config.output)
    artifacts.mkdir(exist_ok=True)
    for fmt in ('pdf','csv'):
        data=call('GET',path+'/report?format='+fmt+('&preset=management' if fmt=='pdf' else ''),actor='owner',binary=True)
        if fmt == 'csv':
            assert XLSX.encode() in data and planned['xlsx-shared-hidden'][0].encode() in data
            assert b'EMP-SYN-837201' not in data and b'735205022' not in data
        else:
            assert data.startswith(b'%PDF-')
        (artifacts/('DLPsimple-file-gateway.'+fmt)).write_bytes(data)
    (artifacts/'gateway-receipts.json').write_text(json.dumps({label: dict(operation=identifier,
        sha256=sha256(text).hexdigest(), media=media, decision=decision, http=status, destinationHttp=200 if decision=='transferred' else 404)
        for label,(identifier,text,status,decision,media) in planned.items()},ensure_ascii=False,indent=2)+'\n')
    print(f'Real S3 bucket: blocked or unsupported files absent; TXT, DOCX and XLSX classification; original bytes verified; {len(events)} events; case {case["id"]}')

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
    parser.add_argument('--office-directory',help='Optional Writer DOCX and Calc XLSX fixtures with the same markers')
    parser.add_argument('--output',required=True)
    with tempfile.TemporaryDirectory(prefix='dlpsimple-file-gateway-check-') as scratch:
        smoke(parser.parse_args(), scratch)
