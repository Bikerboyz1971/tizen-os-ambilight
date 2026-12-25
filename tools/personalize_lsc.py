"""Personalize a generic LSC TEST WGT using a local config. Run ONLY on your own phone.
The output contains the local key: never share or upload it. Re-sign with Apps2Samsung.
"""
import argparse
import ipaddress
import json
import os
from pathlib import Path
import tempfile
import zipfile

def personalize(source, config, destination):
    source, config, destination = map(Path, (source, config, destination))
    if source.resolve() == destination.resolve() or destination.exists():
        raise ValueError("Choose a new output file")
    data = json.loads(config.read_text())
    ip = ipaddress.IPv4Address(data["ip"])
    key = data["key"]
    if not ip.is_private or len(key.encode("utf-8")) != 16 or float(data.get("version", 0)) != 3.5:
        raise ValueError("Invalid LSC 3.5 local configuration")
    with zipfile.ZipFile(source) as src:
        names = [name for name in src.namelist() if name.endswith("/res/lsc.json") or name == "res/lsc.json"]
        if len(names) != 1:
            raise ValueError("Unexpected package layout: do not install")
        name = names[0]
        if json.loads(src.read(name)).get("enabled") is not False:
            raise ValueError("Not the generic disabled test package")
        fd, tmp = tempfile.mkstemp(prefix=".lsc-", dir=destination.parent)
        os.close(fd)
        try:
            with zipfile.ZipFile(tmp, "w") as dst:
                for info in src.infolist():
                    content = json.dumps({"enabled": True, "ip": str(ip), "key": key}).encode() if info.filename == name else src.read(info.filename)
                    dst.writestr(info, content)
            with zipfile.ZipFile(tmp) as dst:
                if dst.testzip() is not None:
                    raise ValueError("Invalid personalized archive")
            os.replace(tmp, destination)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source")
    parser.add_argument("config")
    parser.add_argument("destination")
    args = parser.parse_args()
    try:
        personalize(args.source, args.config, args.destination)
        print("WGT PERSONNALISE — à signer localement avec Apps2Samsung. Ne pas partager.")
    except Exception as e:
        print("ECHEC :", type(e).__name__)
        raise SystemExit(1)
