"""Проверяет плагин настоящими подключениями Terraria к временной копии сервера. Только Windows.

python live_test.py --server <папка сервера> --plugin <PvPArenas.dll> --work <папка для копии>
Рабочая папка сервера не меняется: копия получает свою базу SQLite и свободный порт.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import threading
import time

NAMES = ("Judge", "Alice", "Bob", "Carol", "Dave")


def string(text):
    data = text.encode()
    size, prefix = len(data), b""
    while size >= 128:
        prefix += bytes([size & 127 | 128])
        size >>= 7
    return prefix + bytes([size]) + data


class Reader:
    def __init__(self, data):
        self.data, self.at = data, 0

    def read(self, fmt):
        value = struct.unpack_from("<" + fmt, self.data, self.at)
        self.at += struct.calcsize("<" + fmt)
        return value if len(value) > 1 else value[0]

    def string(self):
        size = shift = 0
        while True:
            part = self.read("B")
            size |= (part & 127) << shift
            shift += 7
            if part < 128:
                break
        self.at += size
        return self.data[self.at - size:self.at].decode(errors="replace")

    def text(self):
        mode, value = self.read("B"), self.string()
        if mode:
            value += " " + " ".join(self.text() for _ in range(self.read("B")))
        return value


class Client:
    """A player that hangs in the air, accepts teleports and trusts the server about health."""

    def __init__(self, port, name):
        self.name, self.slot, self.life, self.max_life = name, None, 100, 100
        self.dead = self.hostile = self.finished = False
        self.position, self.spawn = (0.0, 0.0), (0, 0)
        self.messages, self.floating, self.status = [], [], ""
        self.items, self.world_items, self.tweaked, self.others = {}, {}, [], {}
        self.trace = []
        self.error, self.lock = None, threading.Lock()
        self.socket = socket.create_connection(("127.0.0.1", port), 10)
        self.socket.settimeout(None)
        threading.Thread(target=self.listen, daemon=True).start()
        self.send(1, string("Terraria329"))

    def send(self, kind, data=b""):
        with self.lock:
            self.socket.sendall(struct.pack("<HB", len(data) + 3, kind) + data)

    def listen(self):
        buffer = b""
        try:
            while data := self.socket.recv(65536):
                buffer += data
                while len(buffer) >= 2 and len(buffer) >= (size := struct.unpack_from("<H", buffer)[0]):
                    self.handle(buffer[2], Reader(buffer[3:size]))
                    buffer = buffer[size:]
        except OSError:
            pass
        except Exception as error:
            self.error = error
            raise

    def handle(self, kind, packet):
        if kind == 2:
            self.error = "kicked: " + packet.text()
        elif kind == 3:
            self.slot = packet.read("B")
            colors = bytes(21)
            self.send(4, bytes([self.slot, 0, 0]) + struct.pack("<f", 0) + b"\0" + string(self.name) + b"\0" + b"\0\0" + b"\0" + colors + b"\0\0\0")
            self.send(68, string(f"00000000-0000-0000-0000-0000000000{self.slot:02d}"))
            self.send_life()
            self.send(42, struct.pack("<Bhh", self.slot, 20, 20))
            self.send(50, bytes([self.slot, 0, 0]))
            self.send(147, bytes([self.slot, 0, 0, 0]))
            self.send(6)
        elif kind == 7 and not self.finished and self.spawn == (0, 0):
            packet.read("iBB")
            packet.read("hh")
            self.spawn = packet.read("hh")
            self.position = (self.spawn[0] * 16.0, self.spawn[1] * 16.0 - 42)
            self.send(8, struct.pack("<iiB", -1, -1, 0))
        elif kind == 49:
            self.send_spawn(1)
            self.finished = True
            threading.Thread(target=self.hold, daemon=True).start()
        elif kind == 5:
            who, slot, stack, prefix, item = packet.read("BhhBh")
            if who == self.slot:
                self.items[slot] = (item, stack, prefix)
        elif kind == 12:
            who = packet.read("B")
            self.trace.append((round(time.monotonic() % 1000, 2), "spawn", who, self.dead))
            if who == self.slot and self.finished and self.dead:
                self.dead, self.life = False, self.max_life
                self.position = (self.spawn[0] * 16.0, self.spawn[1] * 16.0 - 42)
                self.send_spawn(0)
                self.send_life()
                self.move(self.position)
        elif kind == 16:
            who, life, limit = packet.read("Bhh")
            if who == self.slot:
                self.life, self.max_life = life, limit
            else:
                self.others[who] = life
        elif kind == 30:
            who, hostile = packet.read("BB")
            self.trace.append((round(time.monotonic() % 1000, 2), "pvp", who, hostile))
            if who == self.slot:
                self.hostile = bool(hostile)
        elif kind == 13:
            who = packet.read("B")
            packet.read("BBBBB")
            x, y = packet.read("ff")
            if who != self.slot and ("at", who, round(x / 16), round(y / 16)) not in (item[1:] for item in self.trace[-6:]):
                self.trace.append((round(time.monotonic() % 1000, 2), "at", who, round(x / 16), round(y / 16)))
        elif kind == 65:
            flags, who, x, y, _ = packet.read("BhffB")
            self.trace.append((round(time.monotonic() % 1000, 2), "teleport", who, round(x / 16), round(y / 16)))
            if flags & 3 == 0 and who == self.slot:
                self.position = (x, y)
                self.send(65, struct.pack("<BhffB", 3, who, x, y, 0))
                self.move(self.position)
        elif kind == 66:
            who, amount = packet.read("Bh")
            if who == self.slot:
                self.life = min(self.max_life, self.life + amount)
        elif kind == 117:
            who = packet.read("B")
            reason = packet.at
            flags = packet.read("B")
            for bit, fmt in enumerate("hhhBhhB"):
                if flags >> bit & 1:
                    packet.read(fmt)
            reason = packet.data[reason:packet.at]
            damage, _, hit, _ = packet.read("hBBb")
            self.last_hit = (who, damage, bool(hit & 1))
            if who == self.slot and not self.dead:
                self.life -= max(1, damage)
                if self.life <= 0:
                    self.dead = True
                    self.send(118, bytes([self.slot]) + reason + struct.pack("<hBB", damage, 1, 1))
        elif kind == 82 and packet.read("H") == 1:
            packet.read("B")
            self.messages.append(packet.text())
        elif kind == 119:
            packet.read("ff")
            packet.read("BBB")
            self.floating.append(packet.text())
        elif kind == 9:
            packet.read("i")
            self.status = packet.text()
        elif kind in (21, 90):
            number = packet.read("h")
            packet.read("ffff")
            stack, prefix, _, item = packet.read("hBBh")
            self.world_items[number] = (item, stack, prefix)
        elif kind == 88:
            self.tweaked.append((packet.read("h"), packet.data[2:]))
        elif kind == 22:
            number, owner = packet.read("hB")
            if owner == self.slot and self.world_items.get(number, (0,))[0]:
                item = self.world_items.pop(number)
                slot = next(slot for slot in range(50) if not self.items.get(slot, (0,))[0])
                self.set_item(slot, *item)
                self.send(151, struct.pack("<h", number))

    def set_item(self, slot, item, stack=1, prefix=0):
        self.items[slot] = (item, stack, prefix)
        self.send(5, struct.pack("<BhhBhB", self.slot, slot, stack, prefix, item, 0))

    def send_life(self):
        self.send(16, struct.pack("<Bhh", self.slot, self.life, self.max_life))

    def send_spawn(self, context):
        self.send(12, struct.pack("<BhhihhBB", self.slot, -1, -1, 0, 0, 0, 0, context))

    def move(self, position):
        self.trace.append((round(time.monotonic() % 1000, 2), "move", self.slot, round(position[0] / 16), round(position[1] / 16)))
        self.position = position
        self.send_position()

    def send_position(self):
        self.send(13, struct.pack("<BBBBBBff", self.slot, 0, 16, 0, 0, 0, *self.position))

    def hold(self):
        # The server applies gravity between the updates.
        try:
            while True:
                if not self.dead:
                    self.send_position()
                time.sleep(.05)
        except OSError:
            pass

    def say(self, text):
        self.send(82, struct.pack("<H", 1) + string("Say") + string(text))

    def attack(self, victim, damage, item=4, projectile=0):
        """Damage as a client reports it: 2 player, 4 projectile type, 5 item type, 6 prefix."""
        flags, reason = 1 | 32 | 64, struct.pack("<h", self.slot)
        if projectile:
            flags |= 16
            reason += struct.pack("<h", projectile)
        reason = bytes([flags]) + reason + struct.pack("<hB", item, 0)
        self.send(117, bytes([victim.slot]) + reason + struct.pack("<hBBb", damage, 1, 2, -1))

    def command(self, text, expected="", seconds=6):
        start = len(self.messages)
        self.say(text)
        return wait(lambda: next((message for message in self.messages[start:] if expected in message), None),
                    f"{self.name}: {text} -> {expected}; got {{}}", seconds, lambda: self.messages[start:])

    def tile(self):
        return self.position[0] / 16, self.position[1] / 16


def wait(check, what, seconds=10, details=lambda: ""):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if result := check():
            return result
        time.sleep(.05)
    raise AssertionError("FAILED: " + (what.format(details()) if "{}" in what else what))


def step(text):
    print("ok:", text, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--plugin", type=Path, required=True)
    parser.add_argument("--work", type=Path, required=True)
    options = parser.parse_args()
    server = options.work / "server"
    if server.exists():
        shutil.rmtree(server)
    shutil.copytree(options.server, server, ignore=shutil.ignore_patterns("data", "logs", "PvPHeal.dll", "*.bak*", "*.vworld"))
    shutil.copy2(options.plugin, server / "ServerPlugins")
    (server / "data").mkdir()

    def config(name, **values):
        path = server / "config" / (name + ".json")
        document = json.loads(path.read_text(encoding="utf-8-sig"))
        path.write_text(json.dumps(document | values), encoding="utf-8")

    config("database", provider="sqlite", sqlitePath="data/live.db")
    config("primary-character-persistence", enabled=True, requireLogin=True, requireCharacterReady=True)
    config("modules", enabled=True)
    settings = server / "config/plugins/PvPArenas"
    settings.mkdir(parents=True, exist_ok=True)
    fast = {"countdownSeconds": 2, "pauseSeconds": 1, "portalSeconds": 2, "combatSeconds": 2, "tournamentNoShowSeconds": 3, "challengeSeconds": 5}
    (settings / "config.json").write_text(json.dumps(fast), encoding="utf-8")

    with (options.work / "server.log").open("wb") as log:
        run_server(server, log, play)
        run_server(server, log, check_restart)


def run_server(server, log, scenario):
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    environment = {key: value for key, value in os.environ.items() if not key.startswith("VEGA_")}
    process = subprocess.Popen([server / "Vega.Server.exe", "--vega-ui=plain", "-ip", "127.0.0.1", "-port", str(port), "-noupnp"], cwd=server,
                               env=environment, stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)

    def console(text):
        process.stdin.write((text + "\n").encode("utf-16-le"))
        process.stdin.flush()

    def listening():
        if process.poll() is not None:
            raise AssertionError("the server has stopped, see server.log")
        with socket.socket() as probe:
            return probe.connect_ex(("127.0.0.1", port)) == 0

    try:
        wait(listening, "server start", 90)
        scenario(port, console)
        console("off")
        process.wait(60)
        assert process.returncode == 0, f"exit code {process.returncode}"
        step("сервер остановился штатно")
    finally:
        if process.poll() is None:
            process.kill()


def check_restart(port, console):
    judge = join(port, "Judge", register=False)
    judge.command("/balance show 24", "77")
    judge.command("/season", "Идёт сезон 2")
    judge.command("/arena list", "d2")
    step("после перезапуска сохранилось всё, даже сделанное за миг до остановки")


def join(port, name, register=True):
    client = Client(port, name)
    wait(lambda: client.finished or client.error, f"{name}: join", 40)
    assert not client.error, client.error
    client.say(f"/{'register' if register else 'login'} Test12345")
    time.sleep(2)
    return client


def play(port, console):
    players = {name: join(port, name) for name in NAMES[:3]}
    judge, alice, bob = players.values()
    console("user group Judge superadmin")
    time.sleep(2)
    x, y = judge.spawn
    # Everything is in the air above the spawn: the clients do not fall.
    y -= 60
    areas = {"lobbyr": (x - 20, y, 40, 10), "gate": (x + 10, y, 8, 10), "field": (x + 60, y, 60, 20), "safe": (x + 60, y, 10, 20),
             "ring": (x - 160, y, 60, 20), "ring2": (x - 260, y, 60, 20)}
    for name, (left, top, width, height) in areas.items():
        console(f"region create {name} {left} {top} {width} {height}")
    time.sleep(1)

    def at(client, tile_x, tile_y=y + 5):
        client.move((tile_x * 16.0, tile_y * 16.0))
        time.sleep(.25)

    at(judge, x)
    judge.command("/arena bypass", "не действуют")
    judge.command("/arena lobby", "сохранена")
    judge.command("/arena create main ffa field", "создана")
    judge.command("/arena safe main safe", "сейв-зона safe")
    at(judge, x + 64)
    judge.command("/arena spawn main", "работает")
    judge.command("/arena portal add main gate main", "готов")
    for arena, left in (("d1", x - 160), ("d2", x - 260)):
        judge.command(f"/arena create {arena} duel {'ring' if arena == 'd1' else 'ring2'}", "создана")
        at(judge, left + 5)
        judge.command(f"/arena spawn {arena} a", "нет спавна b")
        at(judge, left + 50)
        judge.command(f"/arena spawn {arena} b", "работает")
    at(judge, x)
    step("настройка арен командами")

    at(alice, x)
    at(bob, x)
    alice.command("/arena list", "")
    alice.send(30, bytes([alice.slot, 1]))
    time.sleep(.5)
    assert not alice.hostile, "PvP in the lobby"
    step("в лобби PvP не включается")

    at(alice, x + 13)
    time.sleep(1)
    at(alice, x)
    time.sleep(2)
    assert abs(alice.tile()[0] - x) < 2, "left the portal, but was moved"
    at(alice, x + 13)
    at(bob, x + 13)
    wait(lambda: abs(alice.tile()[0] - (x + 64)) < 2 and abs(bob.tile()[0] - (x + 64)) < 2, "portal; {}", details=lambda: (alice.tile(), bob.tile(), alice.floating, alice.messages[-3:]))
    assert "2" in alice.floating and "1" in alice.floating, alice.floating
    step("портал: отсчёт, отмена и телепорт")

    at(alice, x + 90)
    wait(lambda: alice.hostile, "PvP on the arena")
    life = bob.life
    alice.attack(bob, 30)
    time.sleep(.5)
    assert bob.life == life and not bob.hostile, "the safe zone does not protect"
    at(bob, x + 92)
    wait(lambda: bob.hostile, "PvP on the arena; {}", details=lambda: (bob.tile(), x, bob.life, bob.dead, bob.error, bob.slot, bob.trace[-30:], alice.trace[-40:]))
    alice.send(30, bytes([alice.slot, 0]))
    time.sleep(.5)
    alice.attack(bob, 30)
    wait(lambda: bob.life == life - 30, "damage on the arena")
    step("общая арена: сейв-зона защищает, вне её PvP включён и бьёт")

    at(bob, x + 64)
    alice.attack(bob, 10)
    wait(lambda: bob.life <= life - 40, "the safe zone hides a fighting player")
    time.sleep(2.5)
    life = bob.life
    alice.attack(bob, 10)
    time.sleep(.5)
    assert bob.life == life, "the safe zone does not protect after the fight"
    at(bob, x + 92)
    wait(lambda: bob.hostile, "PvP on the arena; {}", details=lambda: (bob.tile(), x, bob.life, bob.dead, bob.error, bob.slot, bob.trace[-30:], alice.trace[-40:]))
    alice.attack(bob, 10)
    time.sleep(.2)
    at(bob, x)
    wait(lambda: bob.tile()[0] > x + 60, "a player escaped from the fight")
    time.sleep(2.5)
    step("в сейв-зону и с арены нельзя сбежать из боя")

    judge.command("/balance set 4 damage 50", "→ 50")
    at(bob, x + 92)
    wait(lambda: bob.hostile, "PvP on the arena; {}", details=lambda: (bob.tile(), x, bob.life, bob.dead, bob.error, bob.slot, bob.trace[-30:], alice.trace[-40:]))
    life = bob.life
    alice.attack(bob, 20)
    wait(lambda: bob.life == life - 10, "changed damage")
    wait(lambda: alice.others.get(bob.slot) == bob.life, "the attacker sees the real health")
    judge.command("/balance set 4 crit 100", "→ 100")
    life = bob.life
    alice.attack(bob, 20)
    wait(lambda: bob.life == life - 20 and bob.last_hit[2], "critical hit")
    judge.command("/balance set p:1 ban 1", "→ 1")
    life = bob.life
    alice.attack(bob, 20, projectile=1)
    alice_notice = wait(lambda: next((text for text in alice.messages if "под запретом" in text), None), "ban notice")
    assert bob.life == life and "Снаряд 1" in alice_notice
    judge.command("/balance reset 4", "сброшено")
    judge.command("/balance history", "Judge")
    step("баланс: урон, крит, запрет, история")

    alice.attack(bob, 500)
    wait(lambda: any("Убит Bob" in text and "опыта" in text for text in alice.messages), "kill credit")
    wait(lambda: not bob.dead and abs(bob.tile()[0] - (x + 64)) < 2, "return to the safe zone; {}", 8, lambda: (bob.tile(), x, bob.life, bob.dead, bob.messages[-4:], bob.trace[-50:], [item for item in alice.trace if item[2] == bob.slot][-30:]))
    judge.command("/stats Alice", "арена 1:0")
    judge.command("/stats Bob", "арена 0:1")
    step("убийство: опыт, статистика, возврат в сейв-зону")

    time.sleep(2.5)
    alice.say("/lobby")
    at(alice, x)
    at(bob, x)
    time.sleep(1)
    alice.command("/duel Bob 2", "Формат")
    alice.command("/duel Bob 3", "Вызов отправлен")
    wait(lambda: any("вызывает тебя" in text for text in bob.messages), "challenge")
    bob.command("/d -", "отклонён")
    alice.command("/dual Bob 3", "Вызов отправлен")
    bob.command("/d +", "принят")
    fight(alice, bob, 2)
    wait(lambda: any("Alice победил Bob 2:0" in text and "+32" in text and "-32" in text for text in judge.messages), "duel result")
    judge.command("/stats Alice", "Рейтинг 1032")
    wait(lambda: abs(alice.tile()[0] - x) < 2 and abs(bob.tile()[0] - x) < 2, "return to the lobby; {}", details=lambda: [(c.tile(), c.dead, c.hostile, c.messages[-3:]) for c in (alice, bob)])
    wait(lambda: not alice.hostile and not bob.hostile, "PvP after a duel")
    step("дуэль по вызову bo3: раунды, счёт, рейтинг, лобби")

    alice.command("/queue", "в очереди")
    bob.command("/queue on", "в очереди")
    wait(lambda: "bo3" in alice.status and "bo3" in bob.status, "duel from the queue")
    wait(lambda: alice.hostile and bob.hostile, "second duel")
    left, top, width, height = areas["ring"] if alice.tile()[0] > x - 190 else areas["ring2"]
    at(judge, left + 30)
    judge.command("/arena bypass", "снова действуют")
    wait(lambda: abs(judge.tile()[0] - x) < 2, "an outsider stays on a duel arena")
    judge.command("/arena bypass", "не действуют")
    life = bob.life
    alice.command("/lobby", "Во время боя")
    alice.command("/logout", "недоступна")
    alice.socket.close()
    wait(lambda: any("Bob победил Alice" in text for text in judge.messages), "disconnect loses the duel")
    step("очередь, посторонние не попадают на арену, выход с сервера — поражение")

    alice = join(port, "Alice", register=False)
    judge.command("/stats Alice", "дуэли 1:1")
    at(alice, x)
    alice.command("/tag winner level", "ник выглядит")
    alice.say("tag check")
    wait(lambda: any("tag check" in text and "winner" not in text and ":" in text for text in judge.messages), "chat tags")
    step("профиль сохраняется, теги")

    judge.set_item(0, 4, 1, 0)
    time.sleep(1.5)
    judge.command("/kit save sword", "сохранён")
    alice.set_item(3, 24, 1, 0)
    time.sleep(1.5)
    alice.command("/kit sword", "Выдан пак")
    wait(lambda: alice.items[0][0] == 4 and alice.items[3][0] == 0, "kit")
    alice.command("/kit back", "возвращён")
    wait(lambda: alice.items[3][0] == 24, "own items")
    judge.command("/balance set 24 usetime 5", "→ 5")
    wait(lambda: alice.tweaked and any(item[0] == 24 for item in alice.items.values()), "changed item is delivered; {}",
         details=lambda: (alice.tweaked, alice.world_items, {slot: item for slot, item in alice.items.items() if item[0]}, alice.messages[-4:]))
    time.sleep(3)
    amount = len(alice.tweaked)
    time.sleep(12)
    assert len(alice.tweaked) == amount, "the item is delivered again and again"
    assert sum(item[0] == 24 for item in alice.items.values()) == 1, alice.items
    step("паки, возврат вещей, выдача изменённого предмета один раз")

    carol, dave = join(port, "Carol"), join(port, "Dave")
    for client in (carol, dave):
        at(client, x)
    judge.command("/tour create 1 5", "Регистрация открыта")
    for client in (alice, bob, carol, dave):
        client.command("/tour join", "записан")
    judge.command("/tour start", "Готово")
    everyone = (alice, bob, carol, dave)
    for _ in range(2):
        active = wait(lambda: [client for client in everyone if client.hostile and "bo1" in client.status][:2], "semifinal", 20)
        first = active[0]
        second = wait(lambda: next((client for client in everyone if client is not first and client.name in first.status and client.hostile), None), "semifinal pair")
        start = len(judge.messages)
        first.attack(second, 900)
        wait(lambda: any(f"{first.name} победил {second.name}" in text for text in judge.messages[start:]), "semifinal result")
        first.status = second.status = ""
        time.sleep(.5)
    finalists = wait(lambda: found if len(found := [client for client in everyone if client.hostile and "bo3" in client.status]) == 2 else None, "final", 20)
    fight(*finalists, 2)
    winner = finalists[0].name
    wait(lambda: any(f"Победитель турнира: {winner}" in text for text in judge.messages), "tournament winner")
    judge.command("/top tournament", f"1. {winner}")
    judge.command(f"/stats {winner}", "выиграно турниров 1")
    step("турнир: сетка, полуфиналы, финал bo3, турнирный рейтинг")

    judge.command("/season new confirm", "Готово")
    judge.command("/season 1", "Сезон 1")
    judge.command(f"/stats {winner}", "Турнирный рейтинг 0")
    step("новый сезон")
    for client in (judge, *everyone):
        assert client.error is None, client.error
    judge.command("/balance set 24 damage 77", "→ 77")


def fight(winner, loser, points):
    for number in range(points):
        wait(lambda: winner.hostile and loser.hostile and not loser.dead, f"round {number + 1}", 20)
        assert loser.life == loser.max_life and winner.life == winner.max_life, "health at the start of a round"
        assert abs(winner.tile()[0] - loser.tile()[0]) > 30, "spawns"
        winner.attack(loser, 900)
        wait(lambda: loser.dead, "death")
        wait(lambda: not winner.hostile, "PvP between rounds")


main()
