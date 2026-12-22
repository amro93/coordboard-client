from __future__ import annotations

import asyncio
import base64
import hashlib
import time
from uuid import UUID

import pytest

from coordboard_client import device_keys
from coordboard_client.secrets import CredentialStoreError, InMemoryCredentialStore

DEVICE = UUID("0191a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b")


def test_a_saved_key_is_loaded_again() -> None:
    store, key = InMemoryCredentialStore(), device_keys.generate()
    assert asyncio.run(device_keys.load(store, "k")) is None
    asyncio.run(device_keys.save(store, "k", key))
    loaded = asyncio.run(device_keys.load(store, "k"))
    assert loaded is not None
    assert device_keys.fingerprint(loaded) == device_keys.fingerprint(key)
    assert (
        device_keys.fingerprint(key) == hashlib.sha256(base64.b64decode(device_keys.public_key_spki(key))).hexdigest()
    )


def test_something_else_under_the_name_is_an_error() -> None:
    store = InMemoryCredentialStore()
    store.items["k"] = b"not a key"
    with pytest.raises(CredentialStoreError, match="does not hold a device key"):
        asyncio.run(device_keys.load(store, "k"))


def test_the_device_assertion_is_short_lived_and_for_the_token_endpoint() -> None:
    key, now = device_keys.generate(), 1_800_000_000.9
    jws = device_keys.device_assertion(key, DEVICE, "https://Board.example.com:443/x", now)
    claims = device_keys.verify_es256(jws, key.public_key())
    assert claims is not None
    jti = UUID(claims.pop("jti"))
    assert jti.version == 7
    assert claims == {
        "iss": str(DEVICE),
        "sub": str(DEVICE),
        "aud": "https://board.example.com/api/v1/coord/devices/token",
        "iat": 1_800_000_000,
        "exp": 1_800_000_060,
    }
    other = device_keys.verify_es256(device_keys.device_assertion(key, DEVICE, "https://b", now), key.public_key())
    assert other is not None
    assert other["jti"] != str(jti)


def test_a_changed_or_foreign_signature_is_refused() -> None:
    key = device_keys.generate()
    jws = device_keys.rotation_proof(key, DEVICE, 5)
    assert device_keys.verify_es256(jws, key.public_key()) is not None
    assert device_keys.verify_es256(jws, device_keys.generate().public_key()) is None
    head, body, signature = jws.split(".")
    assert device_keys.verify_es256(f"{head}.{body}A.{signature}", key.public_key()) is None
    assert device_keys.verify_es256(f"{head}.{body}.AA", key.public_key()) is None
    assert device_keys.verify_es256("x", key.public_key()) is None


@pytest.mark.parametrize("jwt", ["", "a", "a.b.c", "a.é.c", "a.W10.c"])
def test_a_token_that_can_not_be_read_has_no_payload(jwt: str) -> None:
    assert device_keys.read_payload(jwt) is None


def test_uuid7_is_time_ordered() -> None:
    first = device_keys.uuid7()
    time.sleep(0.003)
    second = device_keys.uuid7()
    assert first < second
    assert (first.version, first.variant) == (7, "specified in RFC 4122")
