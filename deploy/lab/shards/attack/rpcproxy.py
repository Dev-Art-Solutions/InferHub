"""A recording TCP proxy in front of a ggml rpc-server: what a stranger's machine sees on the wire.

usage: python rpcproxy.py <listen port> <worker port> <record file>
Every byte the head sends to the worker is appended to <record file>; answers pass through unrecorded.
"""
import asyncio
import sys

LISTEN, WORKER, RECORD = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3]


async def pipe(reader, writer, sink=None):
    try:
        while True:
            data = await reader.read(1 << 20)
            if not data:
                break
            if sink is not None:
                sink.write(data)
                sink.flush()
            writer.write(data)
            await writer.drain()
    except (ConnectionError, asyncio.CancelledError):
        pass
    finally:
        try:
            writer.close()
        except Exception:
            pass


async def serve(client_reader, client_writer):
    worker_reader, worker_writer = await asyncio.open_connection("127.0.0.1", WORKER)
    sink = open(RECORD, "ab")
    try:
        await asyncio.gather(pipe(client_reader, worker_writer, sink), pipe(worker_reader, client_writer))
    finally:
        sink.close()


async def main():
    server = await asyncio.start_server(serve, "127.0.0.1", LISTEN)
    print(f"proxy :{LISTEN} -> :{WORKER}, recording to {RECORD}", flush=True)
    async with server:
        await server.serve_forever()


asyncio.run(main())
