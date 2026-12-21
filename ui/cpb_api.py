# PortPilot - ESPHome native API log bridge.
# Usage: python -u cpb_api.py HOST PORT [NOISE_KEY]
# Prints the same line protocol as the PortPilot helper: "D <base64>", "S <status>", "E <error>", "M <info>".
import asyncio
import base64
import sys
import logging
import threading

logging.disable(logging.CRITICAL)

try:
    sys.stdout.reconfigure(encoding="utf-8")
except Exception:
    pass


def out(line):
    sys.stdout.write(line.replace("\r", " ").replace("\n", " ") + "\n" if not line.startswith("D ") else line + "\n")
    sys.stdout.flush()


try:
    from aioesphomeapi import APIClient, LogLevel
except Exception as exc:  # noqa: BLE001
    out("E aioesphomeapi er ikke installeret: %s" % exc)
    out("S missing")
    sys.exit(3)

HOST = sys.argv[1]
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 6053
KEY = sys.argv[3] if len(sys.argv) > 3 and sys.argv[3] else None


async def main():
    loop = asyncio.get_running_loop()
    stop = asyncio.Event()
    want = {"open": True}
    wake = asyncio.Event()

    def stdin_reader():
        for raw in sys.stdin:
            cmd = raw.strip()
            loop.call_soon_threadsafe(handle, cmd)
        loop.call_soon_threadsafe(stop.set)

    def handle(cmd):
        if cmd == "QUIT":
            stop.set()
        elif cmd == "CLOSE":
            want["open"] = False
        elif cmd == "OPEN":
            want["open"] = True
        elif cmd.startswith("W "):
            out("E Kan ikke sende tekst til en ESPHome-enhed over API'et")
        wake.set()

    threading.Thread(target=stdin_reader, daemon=True).start()

    last_err = None
    while not stop.is_set():
        if not want["open"]:
            wake.clear()
            await wake.wait()
            continue
        dropped = asyncio.Event()

        async def on_stop(expected_disconnect):
            dropped.set()

        cli = APIClient(HOST, PORT, None, noise_psk=KEY, client_info="PortPilot")
        try:
            await asyncio.wait_for(cli.connect(on_stop=on_stop, login=True), 20)
            info = await cli.device_info()
            out("S open")
            out("M Forbundet til %s (%s) — ESPHome %s, %s" % (
                getattr(info, "friendly_name", "") or info.name, info.name,
                getattr(info, "esphome_version", "?"), getattr(info, "model", "") or ""))

            def on_log(msg):
                text = msg.message
                if isinstance(text, (bytes, bytearray)):
                    text = bytes(text).decode("utf-8", "backslashreplace")
                out("D " + base64.b64encode((text + "\n").encode("utf-8")).decode("ascii"))

            res = cli.subscribe_logs(on_log, log_level=LogLevel.LOG_LEVEL_VERY_VERBOSE, dump_config=True)
            if asyncio.iscoroutine(res):
                await res
            last_err = None
            while want["open"] and not stop.is_set() and not dropped.is_set():
                wake.clear()
                waiters = [asyncio.ensure_future(e.wait()) for e in (wake, dropped, stop)]
                await asyncio.wait(waiters, return_when=asyncio.FIRST_COMPLETED)
                for w in waiters:
                    w.cancel()
            if dropped.is_set() and want["open"] and not stop.is_set():
                out("S lost")
            elif not want["open"]:
                out("S yielded")
        except Exception as exc:  # noqa: BLE001
            name = type(exc).__name__
            msg = "%s: %s" % (name, exc)
            if "InvalidEncryptionKey" in name:
                msg = "Forkert API-nøgle — ret den under ✎"
            elif "RequiresEncryption" in name:
                msg = "Enheden kræver en API-nøgle — tilføj den under ✎"
            elif "EncryptionPlaintext" in name:
                msg = "Enheden bruger ikke kryptering — fjern API-nøglen under ✎"
            elif "InvalidAuth" in name:
                msg = "Enheden bruger API-password (forældet) — skift til en encryption key i YAML"
            elif "Connect call failed" in msg or "Timeout" in name or "timed out" in msg.lower():
                msg = "Ingen forbindelse til %s:%s (slukket, forkert IP eller blokeret)" % (HOST, PORT)
            if msg != last_err:
                out("E " + msg)
                last_err = msg
            out("S waiting")
        finally:
            try:
                await cli.disconnect(force=True)
            except Exception:  # noqa: BLE001
                pass
        if want["open"] and not stop.is_set():
            try:
                await asyncio.wait_for(stop.wait(), 3)
            except asyncio.TimeoutError:
                pass
    out("S closed")


asyncio.run(main())
