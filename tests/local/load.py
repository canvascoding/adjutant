"""Populate only the isolated GreenMail instance, never send a message."""
import imaplib, sys, time, statistics, concurrent.futures
from check import seed, call, messages

def populate(part):
    with imaplib.IMAP4("greenmail",3143,timeout=60) as c:
        c.login("alice","fixture")
        for i in range(part,500,8):
            folder=f"Box{i:03}"
            if start==0:
                assert c.create(folder)[0]=="OK"
            for j in range(start+i,stop,500):
                n=j%10000
                data=(f"From: Person {n:05} <p{n:05}@bench.test>\r\nTo: alice@local.test\r\n"
                      f"Subject: Bench {j}\r\n\r\nBody\r\n").encode()
                assert c.append(folder,None,None,data)[0]=="OK"

def search(i):
    t=time.monotonic()
    r=call("search_email_contacts",accountId="alice",query=f"p{i:05}@bench.test")
    assert r["searchComplete"] and r["returned"]==1 and r["contacts"][0]["messageCount"]==max(1,stop//10000),str(r)[:300]
    return (time.monotonic()-t)*1000

start,stop=map(int,sys.argv[2:])
if sys.argv[1]=="seed":
    if not start: seed()
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        list(pool.map(populate,range(8)))
    print("seeded",stop)
else:
    for _ in range(150):
        try:
            search(0)
            break
        except AssertionError:
            time.sleep(2)
    else: raise RuntimeError("index not ready")
    for concurrency in (1,10,25):
        with concurrent.futures.ThreadPoolExecutor(concurrency) as pool:
            times=list(pool.map(search,range(50)))
        print("bench",stop,"parallel",concurrency,"p95_ms",round(sorted(times)[47],1),"mean_ms",round(statistics.mean(times),1))
    assert not messages()
