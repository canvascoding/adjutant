// Run only against the isolated Docker lab with a disposable token.
const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  // The lab has no published ports or external route. Proxy TLS over docker exec.
  const relay = require("node:net").createServer(socket => {
    const child = require("node:child_process").spawn("docker", ["exec","-i",process.env.LAB_RELAY,"python","-uc",`
import os,socket,threading
s=socket.create_connection(("app",8443))
def send():
    while b:=os.read(0,65536): s.sendall(b)
    s.shutdown(socket.SHUT_WR)
threading.Thread(target=send, daemon=True).start()
while b:=s.recv(65536): os.write(1,b)
`]);
    socket.pipe(child.stdin);
    child.stdout.pipe(socket);
    child.stdin.on("error",()=>socket.destroy());
    socket.on("error",()=>child.kill());
    socket.on("close",()=>child.kill());
  });
  await new Promise(resolve=>relay.listen(0,"127.0.0.1",resolve));
  relay.unref();
  const url = new URL("https://127.0.0.1:"+relay.address().port);
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage({ignoreHTTPSErrors:true});
    page.on("pageerror", e=>console.error(e.message.slice(0,120)));
    page.on("console", e=>{if(e.type()==="error" && e.text().includes("Blazor"))console.error("Blazor connection failed")});
    await page.route("**/*", route => new URL(route.request().url()).origin === url.origin ?
      route.continue() : route.abort());
    await page.goto(url.origin+"/admin/ui");
    await page.locator("#token").fill(process.env.LAB_ADMIN);
    await page.locator("button[type=submit]").click();
    const card = page.locator(".account-card").filter({hasText:"alice"}).getByRole("region", {name:"Contact index"});
    await card.getByText("Current", {exact:true}).waitFor();
    assert.equal(await page.getByRole("region", {name:"Contact index"}).count(), 2);
    const stamp = card.locator("dd").last();
    const before = await stamp.innerText();
    await page.waitForFunction(() => window.Blazor !== undefined);
    await card.getByRole("button",{name:"Refresh now"}).click();
    await card.getByText("Refresh queued").waitFor({timeout:5000}).catch(async e=>{
        console.error((await card.innerText()).slice(0,400));
        throw e;
    });
    await stamp.filter({hasNotText:before}).waitFor({timeout:25000});
    await card.getByText(/^Schedule ·/).click();
    const priority = card.getByLabel("Inbox and sent (minutes)");
    await priority.fill("6");
    const paused = card.getByLabel("Pause after current run");
    await paused.check();
    await card.getByRole("button",{name:"Save schedule"}).click();
    await card.getByText("Schedule saved.").waitFor();
    await card.getByText("Paused", {exact:true}).waitFor();
    await card.getByText("Rebuild index",{exact:true}).click();
    await card.getByText("Confirm rebuild",{exact:true}).waitFor();
    await card.getByText("Cancel",{exact:true}).click();
    await paused.uncheck();
    await priority.fill("5");
    await card.getByRole("button",{name:"Save schedule"}).click();
    await card.getByText("Current",{exact:true}).waitFor();
    await card.getByText(/^Last run/).click();
    await card.getByText(/IMAP commands/).waitFor();
    assert.match(await card.innerText(), /[1-9]\d* IMAP commands/);
    await card.getByText("Rebuild index",{exact:true}).click();
    await card.getByText("Confirm rebuild",{exact:true}).click();
    await card.getByText("Refresh queued").waitFor();
    console.log("PASS schedule, pause, resume, worker counters, rebuild confirmation");
    console.log("PASS authenticated admin cards, manual refresh and progress polling");
  } finally { await browser.close(); relay.close(); }
})().catch(err=>{console.error(err.message);process.exitCode=1;});
