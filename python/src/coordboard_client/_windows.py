"""Credential Manager and DPAPI through ctypes (Windows only; the names exist on every OS for the type checker)."""

from __future__ import annotations

import sys


class WindowsApiError(OSError):
    """A refused Windows call, with its error code."""

    def __init__(self, code: int, message: str) -> None:
        super().__init__(f"{message} (error {code})")
        self.code = code


if sys.platform == "win32":
    import ctypes
    import getpass
    from ctypes import wintypes

    _CRED_TYPE_GENERIC = 1
    _CRED_PERSIST_LOCAL_MACHINE = 2
    _ERROR_NOT_FOUND = 1168
    _CRYPTPROTECT_UI_FORBIDDEN = 0x1
    _ENTROPY = b"coordboard-client/v1"  # the .NET client's: each client reads what the other stored

    class _Credential(ctypes.Structure):
        _fields_ = [
            ("Flags", wintypes.DWORD),
            ("Type", wintypes.DWORD),
            ("TargetName", wintypes.LPWSTR),
            ("Comment", wintypes.LPWSTR),
            ("LastWritten", wintypes.FILETIME),
            ("CredentialBlobSize", wintypes.DWORD),
            ("CredentialBlob", ctypes.c_void_p),
            ("Persist", wintypes.DWORD),
            ("AttributeCount", wintypes.DWORD),
            ("Attributes", ctypes.c_void_p),
            ("TargetAlias", wintypes.LPWSTR),
            ("UserName", wintypes.LPWSTR),
        ]

    class _Blob(ctypes.Structure):
        _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.c_void_p)]

    def _system(name: str) -> ctypes.WinDLL:
        return ctypes.WinDLL(name, use_last_error=True, winmode=0x800)  # LOAD_LIBRARY_SEARCH_SYSTEM32

    _advapi32, _crypt32, _kernel32 = _system("advapi32.dll"), _system("crypt32.dll"), _system("kernel32.dll")
    _advapi32.CredReadW.argtypes = [
        wintypes.LPCWSTR,
        wintypes.DWORD,
        wintypes.DWORD,
        ctypes.POINTER(ctypes.POINTER(_Credential)),
    ]
    _advapi32.CredReadW.restype = wintypes.BOOL
    _advapi32.CredWriteW.argtypes = [ctypes.POINTER(_Credential), wintypes.DWORD]
    _advapi32.CredWriteW.restype = wintypes.BOOL
    _advapi32.CredDeleteW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD]
    _advapi32.CredDeleteW.restype = wintypes.BOOL
    _advapi32.CredFree.argtypes = [ctypes.c_void_p]
    _advapi32.CredFree.restype = None
    for _function in (_crypt32.CryptProtectData, _crypt32.CryptUnprotectData):
        _function.argtypes = [
            ctypes.POINTER(_Blob),
            ctypes.c_void_p,
            ctypes.POINTER(_Blob),
            ctypes.c_void_p,
            ctypes.c_void_p,
            wintypes.DWORD,
            ctypes.POINTER(_Blob),
        ]
        _function.restype = wintypes.BOOL
    _kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    _kernel32.LocalFree.restype = ctypes.c_void_p

    def cred_read(target: str) -> bytes | None:
        found = ctypes.POINTER(_Credential)()
        if not _advapi32.CredReadW(target, _CRED_TYPE_GENERIC, 0, ctypes.byref(found)):
            code = ctypes.get_last_error()
            if code == _ERROR_NOT_FOUND:
                return None
            raise WindowsApiError(code, f"CredRead failed for '{target}'")
        try:
            size = found.contents.CredentialBlobSize
            return ctypes.string_at(found.contents.CredentialBlob, size) if size else b""
        finally:
            _advapi32.CredFree(found)

    def cred_write(target: str, blob: bytes) -> None:
        buffer = ctypes.create_string_buffer(blob, max(1, len(blob)))
        credential = _Credential(
            Type=_CRED_TYPE_GENERIC,
            TargetName=target,
            CredentialBlobSize=len(blob),
            CredentialBlob=ctypes.cast(buffer, ctypes.c_void_p),
            Persist=_CRED_PERSIST_LOCAL_MACHINE,
            UserName=getpass.getuser(),
        )
        try:
            if not _advapi32.CredWriteW(ctypes.byref(credential), 0):
                raise WindowsApiError(ctypes.get_last_error(), f"CredWrite failed for '{target}'")
        finally:
            ctypes.memset(buffer, 0, len(buffer))

    def cred_delete(target: str) -> None:
        if not _advapi32.CredDeleteW(target, _CRED_TYPE_GENERIC, 0):
            code = ctypes.get_last_error()
            if code != _ERROR_NOT_FOUND:
                raise WindowsApiError(code, f"CredDelete failed for '{target}'")

    def dpapi(data: bytes, protect: bool) -> bytes:
        """Encrypts or decrypts for the current Windows user, with the client's entropy; never shows a prompt."""
        source = ctypes.create_string_buffer(data, max(1, len(data)))
        entropy = ctypes.create_string_buffer(_ENTROPY, len(_ENTROPY))
        given = _Blob(len(data), ctypes.cast(source, ctypes.c_void_p))
        salt = _Blob(len(_ENTROPY), ctypes.cast(entropy, ctypes.c_void_p))
        result = _Blob()
        call = _crypt32.CryptProtectData if protect else _crypt32.CryptUnprotectData
        try:
            if not call(
                ctypes.byref(given),
                None,
                ctypes.byref(salt),
                None,
                None,
                _CRYPTPROTECT_UI_FORBIDDEN,
                ctypes.byref(result),
            ):
                raise WindowsApiError(ctypes.get_last_error(), f"DPAPI {'protect' if protect else 'unprotect'} failed")
            return ctypes.string_at(result.pbData, result.cbData)
        finally:
            ctypes.memset(source, 0, len(source))
            if result.pbData:
                ctypes.memset(result.pbData, 0, result.cbData)
                _kernel32.LocalFree(result.pbData)

else:

    def _only_on_windows() -> WindowsApiError:
        return WindowsApiError(50, "Windows Credential Manager exists only on Windows")

    def cred_read(target: str) -> bytes | None:
        raise _only_on_windows()

    def cred_write(target: str, blob: bytes) -> None:
        raise _only_on_windows()

    def cred_delete(target: str) -> None:
        raise _only_on_windows()

    def dpapi(data: bytes, protect: bool) -> bytes:
        raise _only_on_windows()
