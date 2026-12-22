"""The device's ECDSA P-256 key and what it signs. The private key (PKCS#8) lives only in the credential store."""

from __future__ import annotations

import base64
import binascii
import hashlib
import json
import os
import time
from typing import Any
from urllib.parse import urlsplit
from uuid import UUID

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature, encode_dss_signature
from cryptography.hazmat.primitives.serialization import (
    Encoding,
    NoEncryption,
    PrivateFormat,
    PublicFormat,
    load_der_private_key,
)

from coordboard_client.config import credential_authority
from coordboard_client.secrets import CredentialStore, CredentialStoreError

PrivateKey = ec.EllipticCurvePrivateKey
PublicKey = ec.EllipticCurvePublicKey


def generate() -> PrivateKey:
    return ec.generate_private_key(ec.SECP256R1())


async def load(store: CredentialStore, name: str) -> PrivateKey | None:
    der = await store.get(name)
    if der is None:
        return None
    try:
        key = load_der_private_key(der, password=None)
    except ValueError:
        key = None
    if not isinstance(key, ec.EllipticCurvePrivateKey) or not isinstance(key.curve, ec.SECP256R1):
        raise CredentialStoreError(f"Credential '{name}' does not hold a device key.")
    return key


async def save(store: CredentialStore, name: str, key: PrivateKey) -> None:
    await store.set(name, key.private_bytes(Encoding.DER, PrivateFormat.PKCS8, NoEncryption()))


def _spki(key: PrivateKey) -> bytes:
    return key.public_key().public_bytes(Encoding.DER, PublicFormat.SubjectPublicKeyInfo)


def public_key_spki(key: PrivateKey) -> str:
    """SubjectPublicKeyInfo DER in base64: what the board stores."""
    return base64.b64encode(_spki(key)).decode()


def fingerprint(key: PrivateKey) -> str:
    """Lower-case hex SHA-256 of the SPKI bytes: what people compare on both screens."""
    return hashlib.sha256(_spki(key)).hexdigest()


# --- Compact JWS with ES256 (r||s signature, as JOSE requires) ---------------------------------------------------------


def _encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def _decode(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def sign_es256(key: PrivateKey, payload: dict[str, Any]) -> str:
    parts = ({"alg": "ES256", "typ": "JWT"}, payload)
    signed = ".".join(_encode(json.dumps(part, separators=(",", ":")).encode()) for part in parts)
    r, s = decode_dss_signature(key.sign(signed.encode(), ec.ECDSA(hashes.SHA256())))
    return f"{signed}.{_encode(r.to_bytes(32, 'big') + s.to_bytes(32, 'big'))}"


def verify_es256(jws: str, key: PublicKey) -> dict[str, Any] | None:
    """The payload when the signature is the key's, else None."""
    signed, _, signature = jws.rpartition(".")
    try:
        raw = _decode(signature)
        if len(raw) != 64:
            return None
        dss = encode_dss_signature(int.from_bytes(raw[:32], "big"), int.from_bytes(raw[32:], "big"))
        key.verify(dss, signed.encode(), ec.ECDSA(hashes.SHA256()))
    except (InvalidSignature, ValueError):
        return None
    return read_payload(signed)


def read_payload(jwt: str) -> dict[str, Any] | None:
    """A JWT's payload, not validated: only to show expiry and claims locally."""
    try:
        payload = json.loads(_decode(jwt.split(".")[1]))
    except (IndexError, ValueError, binascii.Error):
        return None
    return payload if isinstance(payload, dict) else None


def device_assertion(key: PrivateKey, device_id: UUID, server: str, now: float) -> str:
    """Issuer and subject are the device, the audience is the token endpoint; valid 60 s, with a fresh id."""
    issued = int(now)
    return sign_es256(
        key,
        {
            "iss": str(device_id),
            "sub": str(device_id),
            "aud": f"{urlsplit(server).scheme}://{credential_authority(server)}/api/v1/coord/devices/token",
            "iat": issued,
            "exp": issued + 60,
            "jti": str(uuid7()),
        },
    )


def rotation_proof(new_key: PrivateKey, device_id: UUID, now: float) -> str:
    """Signed with the NEW key; sent with the old key's device token."""
    return sign_es256(new_key, {"deviceId": str(device_id), "iat": int(now), "jti": str(uuid7())})


def uuid7() -> UUID:
    """A time-ordered UUID (``uuid.uuid7`` needs Python 3.14)."""
    value = int.from_bytes((time.time_ns() // 1_000_000).to_bytes(6, "big") + os.urandom(10), "big")
    value = value & ~(0xF << 76) | (0x7 << 76)
    return UUID(int=value & ~(0x3 << 62) | (0x2 << 62))
