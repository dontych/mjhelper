#!/usr/bin/env python3
"""
Сборщик законов с forum.majestic-rp.ru -> laws.json.

Запуск (локально / GitHub Actions):
    FORUM_COOKIE="..." python collector/collector.py
    LAW_SOURCES="https://forum.majestic-rp.ru/forums/...; https://forum.majestic-rp.ru/threads/..." \
        python collector/collector.py

Переменные окружения:
    FORUM_COOKIE  — Cookie авторизованного аккаунта (секрет GitHub).
    LAW_SOURCES   — дополнительные URL разделов/тем (через запятую, пробел или перенос строки).
    OUTPUT_FILE   — путь к результату (по умолчанию laws.json).
    MAX_THREADS   — лимит тем на один раздел (по умолчанию 40).

Формат laws.json совместим с кэшем приложения MajHelper:
    [{"Category","Code","Number","Title","Penalty","Body","SourceUrl","Images"?}, ...]
"""
import json
import hashlib
import os
import re
import sys
import time
from html import unescape
from urllib.parse import parse_qs, unquote, urljoin, urlsplit

import requests
from bs4 import BeautifulSoup
from Crypto.Cipher import AES

BASE = "https://forum.majestic-rp.ru"
UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/126.0 Safari/537.36"
)

DEFAULT_SOURCES = [
    # Сервер Memphis: законодательная база и публичные правила сервера.
    "https://forum.majestic-rp.ru/forums/zakonodatel-naya-baza.1471/",
    "https://forum.majestic-rp.ru/forums/memphis.1523/",
    "https://forum.majestic-rp.ru/threads/ustav-pravitel-stva-shtata-san-andreas.3724637/",
    # Дополнительные источники передаются через переменную окружения LAW_SOURCES.
    # Любые разделы/темы других серверов отбрасываются: приложение работает только с Memphis.
]

EXTRA_SOURCES = [
    u.strip()
    for u in re.split(r"[\s,]+", os.environ.get("LAW_SOURCES", ""))
    if u.strip()
]
SOURCES = list(dict.fromkeys(DEFAULT_SOURCES + EXTRA_SOURCES))
COOKIE = os.environ.get("FORUM_COOKIE", "").strip()
OUTPUT_FILE = os.environ.get("OUTPUT_FILE", "laws.json")
MAX_THREADS = int(os.environ.get("MAX_THREADS", "40"))
MAX_FORUMS = int(os.environ.get("MAX_FORUMS", "120"))
MAX_FORUM_DEPTH = int(os.environ.get("MAX_FORUM_DEPTH", "0"))
REQUEST_DELAY = float(os.environ.get("REQUEST_DELAY", "1.5"))
IMAGE_DIR = os.environ.get("IMAGE_DIR", "images")
IMAGE_BASE_URL = os.environ.get(
    "IMAGE_BASE_URL", "https://raw.githubusercontent.com/dontych/mjhelper/main/images"
).rstrip("/")
MAX_IMAGE_BYTES = int(os.environ.get("MAX_IMAGE_BYTES", str(8 * 1024 * 1024)))

NUMBER_LINE = re.compile(r"^(?:Статья\s+(\d+(?:\.\d+){0,2})|(\d+(?:\.\d+){1,2}))\.?\s*(.*)$")
THREAD_URL_RE = re.compile(r"/threads/[^/]+\.\d+$")
FORUM_URL_RE = re.compile(r"/forums/[^/]+\.\d+/?$")
IMG_PLACEHOLDER = re.compile(r"\[\[IMG:([^\]\n]+)\]\]")
_last_request = 0.0


def _throttle() -> None:
    """Небольшая пауза между запросами, чтобы форум не отвечал 429."""
    global _last_request
    wait = REQUEST_DELAY - (time.monotonic() - _last_request)
    if wait > 0:
        time.sleep(wait)
    _last_request = time.monotonic()


def build_session() -> requests.Session:
    s = requests.Session()
    s.headers.update(
        {
            "User-Agent": UA,
            "Accept-Language": "ru-RU,ru;q=0.9",
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        }
    )
    if COOKIE:
        for pair in COOKIE.split(";"):
            if "=" not in pair:
                continue
            name, value = pair.split("=", 1)
            s.cookies.set(name.strip(), value.strip(), domain="forum.majestic-rp.ru", path="/")
    return s


def solve_challenge(session: requests.Session, html: str) -> bool:
    """DDoS-челлендж форума: cookie R3ACTLB = hex(AES-128-CBC-decrypt(c, key=a, iv=b))."""
    m = re.search(r"var\s+_0x[0-9a-f]+\s*=\s*\[(.*?)\]\s*;", html, re.S | re.I)
    if not m:
        return False
    hexes = re.findall(r'"([0-9a-f]{32})"', m.group(1))
    if len(hexes) < 3:
        return False
    a, b, c = (bytes.fromhex(x) for x in hexes[:3])
    value = AES.new(a, AES.MODE_CBC, b).decrypt(c).hex()
    session.cookies.set("R3ACTLB", value, domain="forum.majestic-rp.ru", path="/")
    return True


def get(session: requests.Session, url: str) -> str:
    last_error = None
    for attempt in range(5):
        _throttle()
        try:
            r = session.get(url, timeout=30)
        except requests.RequestException as e:
            last_error = e
            time.sleep(2 * (attempt + 1))
            continue
        if "slowAES" in r.text or "vddosw3data" in r.text:
            if not solve_challenge(session, r.text):
                raise RuntimeError("не удалось решить JS-проверку форума")
            continue
        if r.status_code == 429:
            last_error = RuntimeError("HTTP 429")
            time.sleep(10 * (attempt + 1))
            continue
        if r.status_code >= 400:
            raise RuntimeError(f"HTTP {r.status_code}")
        return r.text
    raise RuntimeError(f"нет ответа: {last_error}")


def is_thread_url(url: str) -> bool:
    return url.startswith(BASE) and "/threads/" in url


IMAGE_EXTENSIONS = {
    "image/png": ".png",
    "image/jpeg": ".jpg",
    "image/jpg": ".jpg",
    "image/gif": ".gif",
    "image/webp": ".webp",
}
_image_cache: dict[str, str | None] = {}


def image_target(url: str) -> str:
    """forum/proxy.php?image=... -> прямой адрес картинки."""
    parts = urlsplit(url)
    if parts.path.endswith("/proxy.php"):
        query = parse_qs(parts.query)
        target = query.get("image", [None])[0]
        if target:
            return unquote(target)
    return url


def download_image(session: requests.Session, url: str) -> tuple[bytes, str] | None:
    target = image_target(url)
    if target.startswith("//"):
        target = "https:" + target
    if not target.startswith("http"):
        return None

    for attempt in range(4):
        _throttle()
        try:
            r = session.get(target, timeout=30)
        except requests.RequestException:
            time.sleep(2 * (attempt + 1))
            continue
        content_type = (r.headers.get("Content-Type") or "").split(";")[0].strip().lower()
        if "text/html" in content_type:
            if "slowAES" in r.text or "vddosw3data" in r.text:
                if not solve_challenge(session, r.text):
                    return None
                continue
            return None
        if r.status_code == 429:
            time.sleep(10 * (attempt + 1))
            continue
        if r.status_code >= 400:
            return None
        if len(r.content) > MAX_IMAGE_BYTES:
            return None

        ext = IMAGE_EXTENSIONS.get(content_type)
        if not ext:
            data = r.content
            if data.startswith(b"\x89PNG\r\n\x1a\n"):
                ext = ".png"
            elif data.startswith(b"\xff\xd8\xff"):
                ext = ".jpg"
            elif data.startswith(b"GIF8"):
                ext = ".gif"
            elif data[:4] == b"RIFF" and data[8:12] == b"WEBP":
                ext = ".webp"
        if not ext or not r.content:
            return None
        return r.content, ext
    return None


def localize_image(session: requests.Session, url: str) -> str | None:
    """Скачивает картинку в images/ и возвращает публичный URL для приложения."""
    if not url:
        return None
    key = image_target(url)
    if key in _image_cache:
        return _image_cache[key]

    digest = hashlib.sha1(key.encode("utf-8")).hexdigest()[:20]
    # Уже скачанную картинку повторно не запрашиваем с форума.
    if os.path.isdir(IMAGE_DIR):
        for name in os.listdir(IMAGE_DIR):
            if name.rsplit(".", 1)[0] == digest:
                result = f"{IMAGE_BASE_URL}/{name}"
                _image_cache[key] = result
                return result

    downloaded = download_image(session, url)
    if not downloaded:
        _image_cache[key] = None
        return None
    data, ext = downloaded
    name = digest + ext
    os.makedirs(IMAGE_DIR, exist_ok=True)
    path = os.path.join(IMAGE_DIR, name)
    if not os.path.exists(path):
        with open(path, "wb") as f:
            f.write(data)
    result = f"{IMAGE_BASE_URL}/{name}"
    _image_cache[key] = result
    print(f"  изображение сохранено: {name}", file=sys.stderr)
    return result


def is_memphis_page(html: str) -> bool:
    """Страница относится к серверу Memphis (заголовок или хлебные крошки)."""
    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    title = " ".join(h1.get_text(" ", strip=True).split()) if h1 else ""
    crumbs = " ".join(a.get_text(" ", strip=True) for a in soup.select(".p-breadcrumbs a"))
    return "memphis" in f"{title} {crumbs}".lower()


def normalize_thread_title(title: str) -> str:
    return re.sub(r"[^0-9a-zа-яё]+", "", (title or "").lower())


def extract_thread_links(html: str, source_url: str) -> list[str]:
    soup = BeautifulSoup(html, "html.parser")
    result, seen = [], set()
    for a in soup.select('a[href*="/threads/"]'):
        href = unescape(a.get("href", ""))
        if href.startswith("/"):
            href = BASE + href
        elif not href.startswith("http"):
            continue
        idx = href.find("/post-")
        if idx > 0:
            href = href[:idx]
        if href.endswith("/latest"):
            href = href[:-7]
        href = href.rstrip("/")
        if not THREAD_URL_RE.search(href):
            continue
        if href not in seen:
            seen.add(href)
            result.append(href)
            if len(result) >= MAX_THREADS:
                break
    return result


def extract_subforum_links(html: str, source_url: str) -> list[str]:
    """Ссылки на подразделы (форумы) внутри страницы раздела; служебные ссылки отбрасываются."""
    soup = BeautifulSoup(html, "html.parser")
    anchors = soup.select('.p-body-content a[href*="/forums/"]') or soup.select('a[href*="/forums/"]')
    current = source_url.rstrip("/") + "/"
    result, seen = [], set()
    for a in anchors:
        href = unescape(a.get("href", ""))
        if href.startswith("/"):
            href = BASE + href
        elif not href.startswith("http"):
            continue
        parts = urlsplit(href)
        if f"{parts.scheme}://{parts.netloc}" != BASE:
            continue
        if not FORUM_URL_RE.search(parts.path):
            continue
        normalized = f"{BASE}{parts.path.rstrip('/')}/"
        if normalized == current or normalized in seen:
            continue
        seen.add(normalized)
        result.append(normalized)
    return result


def html_to_text(html: str) -> str:
    if not html:
        return ""

    def img_repl(match: re.Match) -> str:
        tag = match.group(0)
        low = tag.lower()
        if "smilie" in low or "avatar" in low:
            return ""
        w = re.search(r'width\s*=\s*["\']?(\d+)', tag, re.I)
        h = re.search(r'height\s*=\s*["\']?(\d+)', tag, re.I)
        if (w and int(w.group(1)) <= 24) or (h and int(h.group(1)) <= 24):
            return ""
        src = re.search(r'(?:data-src|src)\s*=\s*["\']([^"\']+)', tag, re.I)
        if not src:
            return ""
        url = unescape(src.group(1)).strip()
        if not url or url.startswith("data:"):
            return ""
        url = urljoin(BASE, url)
        if not url.startswith("http"):
            return ""
        return f"\n[[IMG:{url}]]\n"

    s = re.sub(r"<img\b[^>]*>", img_repl, html, flags=re.I)
    s = re.sub(r"<br\s*/?>", "\n", s, flags=re.I)
    s = re.sub(r"</(p|div|li|tr|h[1-6]|blockquote|td)>", "\n", s, flags=re.I)
    s = re.sub(r"<(script|style)[^>]*>.*?</\1>", "", s, flags=re.I | re.S)
    s = re.sub(r"<[^>]+>", "", s)
    s = unescape(s).replace("\u00a0", " ").replace("\u200b", "").replace("\r", "")
    lines = [re.sub(r"[ \t]+", " ", line).strip() for line in s.split("\n")]
    out, empty = [], 0
    for line in lines:
        if not line:
            empty += 1
            if empty > 1:
                continue
        else:
            empty = 0
        out.append(line)
    return "\n".join(out).strip()


def trim_to(s: str, max_len: int) -> str:
    if not s:
        return ""
    s = re.sub(r"\s+", " ", s).strip()
    return s if len(s) <= max_len else s[: max_len - 1].rstrip() + "…"


def extract_penalty(body: str) -> str:
    best = None
    for m in re.finditer(r"\|\s*([^|\n]+)", body):
        v = m.group(1).strip().rstrip(".")
        if not v:
            continue
        low = v.lower()
        if any(k in low for k in ("demorgan", "warn", "ban", "штраф", "лет", "минут",
                                  "выговор", "арест", "лишение")):
            best = v
            break
    if not best:
        return "—"
    return best if len(best) <= 60 else best[:57].rstrip() + "…"


def classify(title: str) -> str:
    t = (title or "").lower()
    if "конституция" in t:
        return "Конституция"
    if "памятк" in t or "миранд" in t:
        return "Памятки"
    if "кодекс" in t:
        return "Кодексы"
    if any(k in t for k in ("устав", "регламент", "правила", "дисциплинар")):
        return "Уставы и регламенты"
    if "закон" in t:
        return "Законы"
    return "Уставы и регламенты"


def code_for(category: str, title: str) -> str:
    t = (title or "").lower()
    if category == "Конституция":
        return "КН"
    if category == "Памятки":
        return "ПАМ"
    if category == "Законы":
        return "ЗШ"
    if category == "Кодексы":
        if "уголовн" in t:
            return "УК"
        if "процессуальн" in t:
            return "ПК"
        if "административн" in t:
            return "АК"
        if "дорожн" in t:
            return "ДК"
        return "КД"
    return "УСТ"


def derive_title(body: str) -> str:
    """Короткий человеческий заголовок из текста статьи (без 'Статья 1.2')."""
    text = body or ""
    text = re.sub(r"^\s*(?:Статья\s+\d+(?:\.\d+)*|\d+(?:\.\d+)+)[.:]?\s*", "", text, flags=re.I)
    text = text.replace("\r", "").replace("\n", " ")
    text = re.sub(r"\s+", " ", text).strip()
    if not text:
        return ""
    first = re.split(r"(?<=[.!?])\s+", text, maxsplit=1)[0].strip().rstrip(".;:,")
    if not first:
        return ""
    if len(first) > 96:
        cut = first[:96].rsplit(" ", 1)[0].rstrip(" ,;:.")
        return cut + "…"
    return first


def split_into_articles(text: str, thread_title: str) -> list[tuple[str, str, str, list[str]]]:
    items = []
    lines = [line.strip() for line in text.split("\n")]
    pending_heading = None
    cur_number = None
    cur_title = None
    cur_body: list[str] = []
    orphan_images: list[str] = []

    def flush():
        nonlocal cur_number, cur_title, cur_body
        if cur_number is None:
            return
        raw_body = "\n".join(cur_body).strip()
        images = []
        for url in IMG_PLACEHOLDER.findall(raw_body):
            if url not in images:
                images.append(url)
        body = IMG_PLACEHOLDER.sub("", raw_body)
        body = re.sub(r"[ \t]+", " ", body)
        body = re.sub(r"\n[ \t]*\n+", "\n\n", body).strip()
        title = cur_title
        derived = derive_title(body)

        # Не повторяем название темы форума и не оставляем слишком длинный заголовок.
        if (not title or len(title) > 90 or title == thread_title) and len(derived) >= 8:
            title = derived
        if not title or len(title) > 100:
            title = f"{trim_to(thread_title, 70)} — п. {cur_number}"

        items.append((cur_number, title, body, images))
        cur_number = None
        cur_title = None
        cur_body = []

    for line in lines:
        if not line:
            continue
        m = NUMBER_LINE.match(line)
        if m:
            flush()
            cur_number = m.group(1) or m.group(2)
            heading = m.group(3).strip().rstrip(".")
            if "|" in heading:
                heading = heading.split("|", 1)[0].strip().rstrip(".")
            if 0 < len(heading) <= 90:
                cur_title = heading
                pending_heading = None
            else:
                # Длинный заголовок — не название статьи: возьмём его из текста при flush().
                cur_title = thread_title
                pending_heading = None
            cur_body.append(line)
            continue

        if cur_number is not None:
            cur_body.append(line)
            continue

        # Изображения до первой статьи не выбрасываем: они станут иллюстрациями первой статьи.
        for url in IMG_PLACEHOLDER.findall(line):
            if url not in orphan_images:
                orphan_images.append(url)
        rest = IMG_PLACEHOLDER.sub("", line).strip()
        if rest and len(rest) <= 60 and not rest.startswith("|"):
            pending_heading = rest.rstrip(":")

    flush()
    if items and orphan_images:
        number, title, body, images = items[0]
        merged = orphan_images + [url for url in images if url not in orphan_images]
        items[0] = (number, title, body, merged)
    if not items:
        images = []
        for url in IMG_PLACEHOLDER.findall(text):
            if url not in images:
                images.append(url)
        body = IMG_PLACEHOLDER.sub("", text).strip()
        items.append(("1", derive_title(body) or trim_to(thread_title, 90), body, images))
    return items


def parse_thread(html: str, source_url: str) -> list[dict]:
    if not is_memphis_page(html):
        return []
    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    thread_title = " ".join(h1.get_text(" ", strip=True).split()) if h1 else source_url
    post = soup.select_one(".message-body .bbWrapper")
    if not post:
        return []
    text = html_to_text(str(post))
    if not text.strip():
        return []

    category = classify(thread_title)
    code = code_for(category, thread_title)
    out = []
    for number, title, body, images in split_into_articles(text, thread_title):
        item = {
            "Category": category,
            "Code": code,
            "Number": number,
            "Title": title,
            "Penalty": extract_penalty(body),
            "Body": body,
            "SourceUrl": source_url,
        }
        if images:
            item["Images"] = images
        out.append(item)
    return out


def main() -> int:
    session = build_session()
    if not COOKIE:
        print("FORUM_COOKIE не задан — будут доступны только источники без авторизации", file=sys.stderr)

    thread_urls, seen = [], set()
    visited_forums = set()

    def add_thread(link: str) -> None:
        link = link.rstrip("/")
        if link not in seen:
            seen.add(link)
            thread_urls.append(link)

    def visit_forum(url: str, depth: int) -> None:
        url = url.rstrip("/") + "/"
        if url in visited_forums or len(visited_forums) >= MAX_FORUMS:
            return
        visited_forums.add(url)
        indent = "  " * depth
        try:
            html = get(session, url)
        except Exception as e:  # noqa: BLE001
            print(f"ОШИБКА раздел {url}: {e}", file=sys.stderr)
            return
        if not is_memphis_page(html):
            print(f"{indent}{url}: пропущено (не Memphis)", file=sys.stderr)
            return
        links = extract_thread_links(html, url)
        print(f"{indent}{url}: тем {len(links)}", file=sys.stderr)
        for link in links:
            add_thread(link)
        if depth >= MAX_FORUM_DEPTH:
            return
        for sub in extract_subforum_links(html, url):
            visit_forum(sub, depth + 1)

    for source in SOURCES:
        if is_thread_url(source):
            add_thread(source)
        else:
            visit_forum(source, 0)

    records = []
    for url in thread_urls:
        try:
            html = get(session, url)
            items = parse_thread(html, url)
            if not items:
                print(f"  {url}: пропущено (не Memphis или пусто)", file=sys.stderr)
                continue
            soup = BeautifulSoup(html, "html.parser")
            h1 = soup.select_one("h1.p-title-value")
            thread_title = " ".join(h1.get_text(" ", strip=True).split()) if h1 else url
            try:
                thread_id = int(url.rsplit(".", 1)[-1])
            except ValueError:
                thread_id = 0
            title_key = normalize_thread_title(thread_title) or url
            records.append((title_key, thread_id, url, thread_title, items))
            print(f"  {url}: статей {len(items)}", file=sys.stderr)
        except Exception as e:  # noqa: BLE001
            print(f"ОШИБКА тема {url}: {e}", file=sys.stderr)

    # Одинаковые темы (старая и новая редакция) оставляем только в последней версии.
    best: dict[str, tuple[int, str, str, list[dict]]] = {}
    for title_key, thread_id, url, thread_title, items in records:
        if title_key in best and best[title_key][0] >= thread_id:
            print(f"  дубль темы пропущен: {thread_title} ({url})", file=sys.stderr)
            continue
        if title_key in best:
            print(f"  старая версия темы заменена: {best[title_key][2]}", file=sys.stderr)
        best[title_key] = (thread_id, url, thread_title, items)

    articles, keys = [], set()
    for thread_id, url, thread_title, items in best.values():
        for item in items:
            key = (item["Category"], item["SourceUrl"], item["Number"])
            if key in keys:
                continue
            keys.add(key)
            articles.append(item)

    if not articles:
        print("Не удалось получить ни одной статьи", file=sys.stderr)
        return 1

    # Изображения сохраняем в репозиторий, чтобы приложение не зависело от форума.
    localized = 0
    for item in articles:
        if not item.get("Images"):
            continue
        public_urls = []
        for url in item["Images"]:
            public = localize_image(session, url)
            if public and public not in public_urls:
                public_urls.append(public)
        if public_urls:
            item["Images"] = public_urls
            localized += len(public_urls)
        else:
            item.pop("Images", None)
    print(f"Локальных изображений: {localized}", file=sys.stderr)

    with open(OUTPUT_FILE, "w", encoding="utf-8") as f:
        json.dump(articles, f, ensure_ascii=False, indent=2)
        f.write("\n")

    by_cat: dict[str, int] = {}
    for a in articles:
        by_cat[a["Category"]] = by_cat.get(a["Category"], 0) + 1
    print(f"Записано {len(articles)} статей в {OUTPUT_FILE}: {by_cat}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
