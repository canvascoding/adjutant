"""TLS terminator for GreenMail's isolated IMAP test listener."""
import asyncio
import ssl


async def copy(reader, writer):
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    finally:
        writer.close()


async def proxy(reader, writer):
    upstream, sink = await asyncio.open_connection("greenmail", 3143)
    await asyncio.gather(copy(reader, sink), copy(upstream, writer))


async def main():
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain("/tls/cert.pem", "/tls/key.pem")
    server = await asyncio.start_server(proxy, "0.0.0.0", 993, ssl=context)
    await server.serve_forever()


asyncio.run(main())
