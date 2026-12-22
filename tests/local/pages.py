"""Isolated GreenMail + DAV fixture. No outbound delivery."""
from check import call, seed, messages
from email.message import EmailMessage
from urllib.error import HTTPError
import imaplib, time, sys, json

def read(tool, **args):
    for attempt in range(3):
        try:
            return call(tool, **args)
        except HTTPError as exc:
            if exc.code != 429 or attempt == 2:
                raise
            time.sleep(61)

def pages(tool, field, key, expected=None, **args):
    ids=set()
    page=read(tool,**args)
    assert page['hasMore'], str(page)[:250]
    if tool=='resolve_contact':
        for bad in [dict(query="missing"),dict(accountId="bob")]:
            call(tool,error=True,**{**args,**bad,"cursor":page["nextCursor"]})
        call("search_email_contacts",error=True,**args,cursor=page["nextCursor"])
        call(tool,error=True,**args,cursor=page["nextCursor"]+"x")
    while True:
        assert len(json.dumps(page,separators=(',',':'),ensure_ascii=False).encode())<=16384
        assert page["returned"]==len(page[field]) and page["returned"]<=args.get('count',30)
        for row in page[field]:
            assert row[key] not in ids, row[key]
            ids.add(row[key])
        if not page["hasMore"]:break
        assert page['nextCursor']
        page=read(tool,**args,cursor=page["nextCursor"])
    assert page["nextCursor"] is None and page['searchComplete'],str(page)[:200]
    assert len(ids)==page["totalMatches"] and (expected is None or expected==len(ids)),len(ids)
    print("PASS",tool,len(ids))
    return ids

if sys.argv[1]=="seed":
    seed()
    with imaplib.IMAP4("greenmail",3143) as c:
        c.login("alice","fixture")
        for i in range(205):
            assert c.create(f"Test{i:03}")[0]=="OK"
        for i in range(76):
            msg=EmailMessage()
            msg["From"]=f"Person {i} <person{i}@history.example>"
            msg["To"]="alice@local.test"
            msg["Subject"]="Redneedle"
            msg.set_content("hi")
            if i==0:
                for j in range(51):
                    msg.add_attachment(b"test",maintype="application",subtype="octet-stream",filename=f"{j}.txt")
            assert c.append(f"Test{i*2:03}",None,None,msg.as_bytes())[0]=='OK'
    sys.exit()

args=dict(accountId="alice",count=30)
pages("list_mail_folders","folders","path",accountId="alice",count=50)
pages("search_emails","emails","id",76,query="Redneedle",**args)
hit=read("search_emails",accountId="alice",folder="Test000")["emails"][0]
attachments=[]
cursor=None
while True:
    r=read("get_email_details",accountId="alice",emailId=hit["id"],mode="metadata",attachmentCursor=cursor)
    attachments.extend(a["name"] for a in r["attachments"])
    cursor=r["nextAttachmentCursor"]
    if not cursor: break
assert len(set(attachments))==len(attachments)==51
print("PASS attachments",len(attachments))
for i in range(90):
    if read("search_email_contacts",query="history.example",**args)["searchComplete"]:break
    time.sleep(1)
pages("resolve_contact","contacts","email",76,query="history.example",**args)
pages("search_email_contacts","contacts","email",76,query="history.example",**args)
pages("search_contacts","contacts","id",75,accountId="book",query="Álvarez Escuela",count=20)
pages("get_contacts","contacts","id",10002,accountId="book",count=30)
pages("get_calendar_events","events","id",5000,accountId="digest",timeZone="UTC",startDate="2026-12-20",endDate="2026-12-20",count=30)
assert not messages()
print("PASS pagination, Mailpit empty")
