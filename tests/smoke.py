import argparse
import contextlib
import http.server
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid


def unused_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


class ProductPage(http.server.BaseHTTPRequestHandler):
    price = "1234.50"
    requests = 0

    def do_GET(self):
        type(self).requests += 1
        product = {
            "@type": "Product",
            "name": "Smoke gift",
            "offers": {
                "@type": "Offer",
                "price": self.price,
                "priceCurrency": "DKK",
                "url": "/buy",
            },
        }
        body = (
            '<script type="application/ld+json">'
            + json.dumps(product)
            + "</script>"
        ).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/html")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


def wait_for(check, process, log):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise AssertionError(f"App exited early:\n{log.read_text()}")
        if check():
            return
        time.sleep(0.1)
    raise AssertionError(f"App did not become ready:\n{log.read_text()}")


class App:
    def __init__(self, args, data, port):
        self.args = args
        self.data = data
        self.url = f"http://127.0.0.1:{port}"

    def command(self, mode, name):
        if self.args.image:
            command = [
                "docker", "run", "--rm", "-i", "--network", "host",
                "--name", name,
                "-e", "CLASSONE_DATABASE_PATH=/data/people.db",
                "-e", f"ASPNETCORE_URLS={self.url}",
                "--mount", f"type=bind,source={self.data},target=/data",
            ]
            if mode in ("console", "console-only"):
                return command + [
                    "--entrypoint", "dotnet", self.args.image, "ClassOne.dll"
                ] + (["--console-only"] if mode == "console-only" else [])
            return command + [self.args.image] + (
                ["--monitor-only"] if mode == "monitor" else []
            )
        return [self.args.dotnet, str(Path(self.args.dll).resolve())] + {
            "console": [],
            "console-only": ["--console-only"],
            "web": ["--web-only"],
            "monitor": ["--monitor-only"],
        }[mode]

    @contextlib.contextmanager
    def run(self, mode, input_text=None, name=None):
        name = name or f"julegave-smoke-{uuid.uuid4().hex}"
        log = self.data.parent / f"{name}.log"
        with log.open("w") as output:
            process = subprocess.Popen(
                self.command(mode, name),
                stdin=subprocess.PIPE if input_text is not None else subprocess.DEVNULL,
                stdout=output,
                stderr=subprocess.STDOUT,
                env=self.environment(),
                text=True,
            )
            try:
                if input_text is not None:
                    process.communicate(input_text, timeout=30)
                    assert process.returncode == 0, log.read_text()
                yield process, log
            finally:
                if process.poll() is None:
                    if self.args.image:
                        subprocess.run(
                            ["docker", "stop", "--time", "10", name],
                            check=True, stdout=subprocess.DEVNULL, timeout=20,
                        )
                    else:
                        process.terminate()
                    try:
                        process.wait(timeout=15)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
                        raise AssertionError(f"Shutdown timed out:\n{log.read_text()}")
        assert process.returncode == 0, log.read_text()

    def environment(self):
        environment = os.environ.copy()
        environment["CLASSONE_DATABASE_PATH"] = str(self.data / "people.db")
        environment["ASPNETCORE_URLS"] = self.url
        return environment

    def edit(self, input_text, container=None, extra_args=(), expect_success=True):
        if self.args.image and container is not None:
            command = [
                "docker", "exec", "-i", container,
                "dotnet", "ClassOne.dll", "--console-only",
            ]
        else:
            command = self.command("console-only", f"julegave-smoke-{uuid.uuid4().hex}")
        result = subprocess.run(
            command + list(extra_args), input=input_text, capture_output=True,
            text=True, env=self.environment(), timeout=30,
        )
        assert (result.returncode == 0) == expect_success, result.stdout + result.stderr
        return result

    def get(self, path):
        with urllib.request.urlopen(self.url + path, timeout=2) as response:
            return response.read()

    def ready(self):
        try:
            self.get("/api/read-only/people")
            return True
        except (urllib.error.URLError, TimeoutError):
            return False

    def price(self):
        with sqlite3.connect(self.data / "people.db") as connection:
            return connection.execute("SELECT Price FROM Gifts").fetchone()[0]


def main():
    parser = argparse.ArgumentParser()
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--image")
    target.add_argument("--dll")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--case", choices=["all", "console", "web", "monitor"], default="all")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="julegave-smoke-") as temporary:
        data = Path(temporary) / "data"
        data.mkdir(mode=0o777)
        data.chmod(0o777)  # Allow the image's non-root user to write the bind mount.
        app = App(args, data, unused_port())
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), ProductPage)
        thread = threading.Thread(target=server.serve_forever)
        thread.start()
        try:
            source = f"http://127.0.0.1:{server.server_port}/product"
            with app.run("console", f"1\nSmoke Person\n2\n{source}\nSmoke Person\nDescription\n0\n"):
                pass
            assert app.price() == 1234.5, "Product lookup/Danish price parsing failed"
            with sqlite3.connect(data / "people.db") as connection:
                links = connection.execute(
                    "SELECT PriceRunnerPageUrl, PriceRunnerUrl FROM Gifts"
                ).fetchone()
            assert links == (source, source.replace("/product", "/buy")), links
            print("PASS console entry, native SQLite, and Danish product price parsing")

            if args.case in ("all", "console"):
                requests = ProductPage.requests
                app.edit("0\n")
                app.edit("")
                assert ProductPage.requests == requests, "Console-only started a monitor"
                assert not app.ready(), "Console-only unexpectedly served HTTP"
                for mode in ("--web-only", "--monitor-only"):
                    result = app.edit("", extra_args=[mode], expect_success=False)
                    assert "cannot be combined" in result.stderr, result.stderr
                print("PASS console-only isolation, EOF, and incompatible modes")

            if args.case in ("all", "web"):
                expected_people = [{"id": 1, "name": "Smoke Person"}]
                for iteration in range(2):
                    name = f"julegave-smoke-{uuid.uuid4().hex}"
                    with app.run("web", name=name) as (process, log):
                        wait_for(app.ready, process, log)
                        assert b"<!doctype html>" in app.get("/"), "Published HTML missing"
                        people = json.loads(app.get("/api/read-only/people"))
                        assert people == expected_people, people
                        gifts = json.loads(app.get("/api/read-only/people/1/gifts"))
                        assert gifts["gifts"][0]["name"] == "Smoke gift", gifts
                        assert gifts["gifts"][0]["price"] == 1234.5, gifts
                        try:
                            app.get("/api/read-only/people/0/gifts")
                            raise AssertionError("Missing person did not return 404")
                        except urllib.error.HTTPError as error:
                            assert error.code == 404, error.code
                        assert "Action (" not in log.read_text(), "Headless console loop ran"
                        if iteration == 0:
                            app.edit(
                                "1\nLive Person\n2\n\nLive gift\n25\nLive Person\nDescription\n\n0\n",
                                container=name,
                            )
                            expected_people.append({"id": 2, "name": "Live Person"})
                            expected_people.sort(key=lambda person: person["name"])
                            people = json.loads(app.get("/api/read-only/people"))
                            assert people == expected_people, people
                            gifts = json.loads(app.get("/api/read-only/people/2/gifts"))
                            gift = gifts["gifts"][0]
                            assert gift["name"] == "Live gift" and gift["price"] == 25, gifts
                            app.edit(f"3\nLive Person\n{gift['id']}\n0\n", container=name)
                            gifts = json.loads(app.get("/api/read-only/people/2/gifts"))
                            assert gifts["gifts"] == [], gifts
                            app.edit("", container=name)
                            assert process.poll() is None, "Console exit stopped the service"
                            assert app.ready(), "Service unavailable after console exit"
                            print("PASS live console edits, gift removal, and independent exit")
                print("PASS headless HTTP, published frontend, shutdown, and persistence")

            if args.case in ("all", "monitor"):
                ProductPage.price = "999.50"
                with app.run("monitor") as (process, log):
                    wait_for(lambda: app.price() == 999.5, process, log)
                    assert not app.ready(), "Monitor-only unexpectedly served HTTP"
                assert app.price() == 999.5, "Monitor update was not persisted"
                with sqlite3.connect(data / "people.db") as connection:
                    assert connection.execute(
                        "SELECT PriceRunnerPageUrl FROM Gifts"
                    ).fetchone()[0] == source, "Monitor changed the source page"
                print("PASS monitor-only price refresh and source URL preservation")
        finally:
            server.shutdown()
            server.server_close()
            thread.join()


if __name__ == "__main__":
    main()
