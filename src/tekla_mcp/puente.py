"""Cliente de los puentes .NET: un proceso hijo por programa, JSON por líneas en stdin/stdout."""

from __future__ import annotations

import json
import os
import subprocess
import threading
from pathlib import Path
from typing import Any

RAIZ = Path(os.environ.get("TEKLA_MCP_RAIZ", Path(__file__).resolve().parents[2]))


class PuenteError(Exception):
    """El puente contestó con un error (del programa o del código)."""

    def __init__(self, mensaje: str, traza: str | None = None):
        super().__init__(mensaje)
        self.traza = traza


class PuenteNoDisponible(Exception):
    """El ejecutable del puente no existe o se ha muerto."""


class Puente:
    def __init__(self, nombre: str, exe: Path):
        self.nombre = nombre
        self.exe = exe
        self._proc: subprocess.Popen | None = None
        self._cerrojo = threading.Lock()
        self._n = 0

    def _arrancar(self) -> subprocess.Popen:
        if self._proc is not None and self._proc.poll() is None:
            return self._proc
        if not self.exe.is_file():
            raise PuenteNoDisponible(f"Falta el puente {self.nombre}: {self.exe}. Ejecuta compilar.ps1.")
        self._proc = subprocess.Popen(
            [str(self.exe)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            encoding="utf-8",
            cwd=str(self.exe.parent),
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        return self._proc

    def _leer(self, proc: subprocess.Popen) -> dict[str, Any] | None:
        """La respuesta a la petición en curso; None si el puente se ha cerrado. Salta lo que no sea suyo: el programa
        que arranca el puente puede heredar su salida y escribir en ella."""
        while linea := proc.stdout.readline():
            try:
                resp = json.loads(linea)
            except ValueError:
                continue
            if isinstance(resp, dict) and resp.get("id") == self._n:
                return resp
        return None

    def llamar(self, cmd: str, args: dict[str, Any] | None = None, timeout: int | None = None) -> Any:
        args = {k: v for k, v in (args or {}).items() if v is not None}
        if timeout:
            args["timeout"] = timeout
        with self._cerrojo:
            proc = self._arrancar()
            self._n += 1
            try:
                proc.stdin.write(json.dumps({"id": self._n, "cmd": cmd, "args": args}, ensure_ascii=False) + "\n")
                proc.stdin.flush()
                resp = self._leer(proc)
            except OSError as exc:
                self.cerrar()
                raise PuenteNoDisponible(f"El puente {self.nombre} se ha cerrado: {exc}") from None
            if resp is None:
                self.cerrar()
                raise PuenteNoDisponible(f"El puente {self.nombre} se ha cerrado sin contestar a «{cmd}».")
        if not resp.get("ok"):
            raise PuenteError(resp.get("error") or "error sin mensaje", resp.get("traza"))
        return resp.get("result")

    def cerrar(self) -> None:
        if self._proc is not None:
            try:
                self._proc.kill()
            except OSError:
                pass
            self._proc = None


tsd = Puente("tsd", RAIZ / "puentes" / "TsdBridge" / "bin" / "Release" / "net8.0" / "TsdBridge.exe")
structures = Puente("structures", RAIZ / "puentes" / "TeklaBridge" / "bin" / "Release" / "net48" / "TeklaBridge.exe")
