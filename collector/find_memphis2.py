import importlib.util
from urllib.parse import urljoin

from bs4 import BeautifulSoup

spec = importlib.util.spec_from_file_location("c", "collector/collector.py")
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

BASE = "https://forum.majestic-rp.ru"
session = m.build_session()


def fetch(url):
    try:
        html = m.get(session, url)
        print(f"OK {url} len={len(html)}", flush=True)
        return html
    except Exception as e:  # noqa: BLE001
        print(f"ERR {url} {e}", flush=True)
        return ""


def dump_memphis(html, label):
    soup = BeautifulSoup(html, "html.parser")
    print(f"---- {label}: anchors with memphis ----", flush=True)
    seen = set()
    for a in soup.find_all("a", href=True):
        href = a["href"]
        text = " ".join(a.get_text(" ", strip=True).split())
        if "memphis" in (href + " " + text).lower():
            key = (href, text)
            if key not in seen:
                seen.add(key)
                print(f"  {href} | {text[:120]}", flush=True)
    print(f"---- {label}: forum anchors ----", flush=True)
    seen = set()
    for a in soup.select('a[href*="/forums/"]'):
        href = a.get("href", "")
        text = " ".join(a.get_text(" ", strip=True).split())
        if not text or "/mark-read" in href or "/watch" in href or "index.rss" in href:
            continue
        if href not in seen:
            seen.add(href)
            print(f"  {href} | {text[:90]}", flush=True)


for url in [BASE + "/forums/", BASE + "/", BASE + "/forums/memphis.1523/"]:
    html = fetch(url)
    if html:
        dump_memphis(html, url)

print("---- category links ----", flush=True)
root = fetch(BASE + "/")
if root:
    soup = BeautifulSoup(root, "html.parser")
    seen = set()
    for a in soup.select('a[href*="/categories/"]'):
        href = a.get("href", "")
        text = " ".join(a.get_text(" ", strip=True).split())
        if href not in seen:
            seen.add(href)
            print(f"  {href} | {text[:100]}", flush=True)
