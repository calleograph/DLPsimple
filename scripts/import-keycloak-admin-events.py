#!/usr/bin/env python3
"""Read the approved Keycloak Admin Event projection and deliver it to DLPsimple."""

import argparse
import datetime as dt
import json
import pathlib
import re
import ssl
import urllib.error
import urllib.parse
import urllib.request
import uuid


NAMESPACE = uuid.UUID("c1977cb9-b2be-4bdf-ba8d-f9635679dd34")
SOURCE = "keycloak-admin"
MAX_ROWS = 2_000
ACTIONS = {"CREATE": "created", "UPDATE": "updated", "DELETE": "deleted"}
RESOURCES = {"USER": "users", "GROUP": "groups"}


class RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Api:
    def __init__(self, origin, ca):
        url = urllib.parse.urlsplit(origin)
        if (url.scheme != "https" or not url.hostname or url.username is not None or url.password is not None
                or url.path not in ("", "/") or url.query or url.fragment):
            raise ValueError("Укажите начало HTTPS-адреса без пути и параметров.")
        self.origin = f"https://{url.netloc}"
        self.token = ""
        self.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=ca)),
            RejectRedirect())

    def request(self, path, body=None, *, form=False, maximum=8 * 1024 * 1024):
        headers = {"Accept": "application/json"}
        data = None
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        if body is not None:
            headers["Content-Type"] = "application/x-www-form-urlencoded" if form else "application/json"
            data = (urllib.parse.urlencode(body) if form else json.dumps(body)).encode()
        with self.opener.open(urllib.request.Request(self.origin + path, data=data, headers=headers), timeout=30) as reply:
            raw = reply.read(maximum + 1)
        if len(raw) > maximum:
            raise ValueError("Ответ API слишком велик. Сузьте период.")
        return json.loads(raw) if raw else None


class SourceState(ValueError):
    def __init__(self, state, message):
        super().__init__(message)
        self.state = state


def read_secret(path):
    with path.open(encoding="ascii") as stream:
        return stream.read(1025).strip()


def uid(value):
    parsed = uuid.UUID(value)
    if not parsed.int or str(parsed) != value:
        raise ValueError("Ожидался ненулевой идентификатор UUID.")
    return parsed


def project(row, start, end):
    kind = row.get("resourceType")
    operation = row.get("operationType")
    if kind not in RESOURCES or operation not in ACTIONS:
        return None
    target = row.get("resourcePath", "")
    prefix = RESOURCES[kind] + "/"
    if not isinstance(target, str) or not target.startswith(prefix) or "/" in target[len(prefix):]:
        return None

    try:
        milliseconds = row["time"]
        if type(milliseconds) is not int or not start <= milliseconds <= end:
            raise ValueError
        at = (dt.datetime(1970, 1, 1, tzinfo=dt.timezone.utc) + dt.timedelta(milliseconds=milliseconds)).isoformat()
        native = uid(row["id"])
        target_id = uid(target[len(prefix):])
        actor = uid(row["authDetails"]["userId"])
        actor_realm = uid(row["authDetails"]["realmId"])
        realm = uid(row["realmId"])
        error = row.get("error")
        if error is not None and (not isinstance(error, str) or not error.strip()):
            raise ValueError
    except (AttributeError, KeyError, TypeError, ValueError, OverflowError):
        return None

    return {"id": str(uuid.uuid5(NAMESPACE, f"{realm}/{native}")), "occurredAt": at,
            "category": "corporate", "source": SOURCE, "account": f"keycloak:{actor}",
            "action": f"{kind.lower()}-{ACTIONS[operation]}", "result": "success" if error is None else "failure",
            "context": {"operationId": str(native), "objectId": str(target_id), "realmId": str(realm),
                        "actorRealmId": str(actor_realm)}}


def collect(config):
    keycloak = Api(config.keycloak_origin, config.keycloak_ca)
    secret = read_secret(config.client_secret_file)
    if not re.fullmatch(r"[!-~]{1,256}", secret):
        raise ValueError("Проверьте файл секрета клиента Keycloak.")
    token = keycloak.request(f"/realms/{config.realm}/protocol/openid-connect/token",
        {"grant_type": "client_credentials", "client_id": config.client_id,
         "client_secret": secret, "scope": "kc-admin-api"}, form=True)
    keycloak.token = token["access_token"]
    realm = f"/admin/realms/{config.realm}"

    def check_policy():
        policy = keycloak.request(realm + "/events/config")
        if policy.get("adminEventsEnabled") is not True:
            raise SourceState("audit-disabled", "В Keycloak отключено сохранение административного аудита.")
        if policy.get("adminEventsDetailsEnabled") is not False:
            raise SourceState("details-enabled", "Отключите Include Representation для административного аудита Keycloak.")

    check_policy()
    bounds = {"dateFrom": config.start, "dateTo": config.end, "max": MAX_ROWS + 1}
    rows = keycloak.request(realm + "/admin-events?" + urllib.parse.urlencode(bounds))
    if not isinstance(rows, list) or not all(isinstance(row, dict) for row in rows):
        raise ValueError("Keycloak вернул журнал в неожиданном формате.")
    if any(row.get("representation") is not None for row in rows):
        raise SourceState("details-enabled", "В запрошенном периоде есть записи с Representation. Импорт остановлен.")
    if len(rows) > MAX_ROWS:
        raise SourceState("batch-limit", "За период найдено больше 2000 записей. Сузьте период и повторите импорт.")
    check_policy()
    events = [event for row in rows if (event := project(row, config.start, config.end)) is not None]
    return events, len(rows) - len(events)


def milliseconds(value):
    parsed = dt.datetime.fromisoformat(value)
    if parsed.utcoffset() is None:
        raise ValueError("Укажите время в ISO 8601 с часовым поясом.")
    return int(parsed.timestamp() * 1000)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="HTTPS DLPsimple")
    parser.add_argument("--key-file", required=True, type=pathlib.Path)
    parser.add_argument("--ca", help="УЦ DLPsimple")
    parser.add_argument("--keycloak-origin", required=True)
    parser.add_argument("--keycloak-ca")
    parser.add_argument("--realm", required=True)
    parser.add_argument("--client-id", required=True)
    parser.add_argument("--client-secret-file", required=True, type=pathlib.Path)
    parser.add_argument("--from", required=True, dest="start")
    parser.add_argument("--to", required=True, dest="end")
    config = parser.parse_args()
    try:
        if not re.fullmatch(r"[a-zA-Z0-9._-]{1,80}", config.realm) or config.realm in (".", "..") or config.realm == "master":
            raise ValueError("Укажите имя отдельного корпоративного realm Keycloak.")
        config.start, config.end = milliseconds(config.start), milliseconds(config.end)
        if not 0 < config.end - config.start <= 86_400_000:
            raise ValueError("Допустим период от одной миллисекунды до суток.")
        dlp = Api(config.origin, config.ca)
        dlp.token = read_secret(config.key_file)
        if not re.fullmatch(r"[0-9a-f]{64}", dlp.token):
            raise ValueError("Проверьте файл ключа зарегистрированного источника DLPsimple.")

        def heartbeat(version, state):
            dlp.request("/api/v1/device/heartbeat", {"version": "keycloak-admin-v1", "policyVersion": version,
                "queueDepth": 0, "sourceStatus": {SOURCE: state}})

        policy = dlp.request("/api/v1/device/policy")
        version = policy["version"]
        if not policy["enabled"] or "corporate" not in policy["categories"]:
            heartbeat(version, "disabled")
            raise ValueError("Действующая политика DLPsimple должна разрешать события корпоративных систем.")
        try:
            events, unsupported = collect(config)
        except SourceState as error:
            heartbeat(version, error.state)
            raise
        except (OSError, ValueError, KeyError, TypeError) as error:
            heartbeat(version, "source-unavailable")
            if isinstance(error, urllib.error.HTTPError):
                raise ValueError(f"API Keycloak вернул HTTP {error.code}.") from None
            raise ValueError("Не удалось прочитать административный аудит Keycloak.") from None
        totals = dict(accepted=0, duplicates=0, discarded=0)
        for start in range(0, len(events), 100):
            response = dlp.request("/api/v1/device/events", {"events": events[start:start + 100]})
            for name in totals:
                totals[name] += response[name]
        heartbeat(version, "policy-rejected-events" if totals["discarded"] else
            "unsupported-records" if unsupported else "ready" if events else "no-matching-events")
        print(json.dumps({**totals, "unsupported": unsupported}))
        return int(totals["discarded"] > 0)
    except urllib.error.HTTPError as error:
        parser.exit(1, f"API DLPsimple вернул HTTP {error.code}.\n")
    except (OSError, KeyError, TypeError):
        parser.exit(1, "Ошибка чтения конфигурации или обмена с DLPsimple.\n")
    except ValueError as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    raise SystemExit(main())
