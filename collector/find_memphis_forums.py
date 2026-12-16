import importlib.util
from collections import deque
from urllib.parse import urlsplit

from bs4 import BeautifulSoup

spec = importlib.util.spec_from_file_location("c", "collector/collector.py")
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

BASE = "https://forum.majestic-rp.ru"
START = BASE + "/"
LIMIT = 260
DEPTH = 3

session = m.build_session()
queue = deque([(START, 0)])
seen = set()
nodes = []

while queue and len(seen) < LIMIT:
    url, depth = queue.popleft()
    key = url.rstrip("/")
    if key in seen:
        continue
    seen.add(key)
    try:
        html = m.get(session, url)
    except Exception as e:  # noqa: BLE001
        print("ERR", depth, url, e, flush=True)
        continue

    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    title = " ".join(h1.get_text(" ", strip=True).split()) if h1 else ""
    crumbs = " > ".join(a.get_text(" ", strip=True) for a in soup.select(".p-breadcrumbs a"))
    thread_links = len(m.extract_thread_links(html, url))
    sub_links = m.extract_subforum_links(html, url)
    nodes.append((depth, title, url, crumbs, thread_links, len(sub_links)))

    memphis = "memphis" in (title + " " + crumbs).lower()
    if memphis or depth == 0:
        print(
            f"NODE d={depth} threads={thread_links} subs={len(sub_links)} | {title} | {url} | {crumbs}",
            flush=True,
        )

    if depth < DEPTH:
        for sub in sub_links:
            if sub.rstrip("/") not in seen:
                queue.append((sub, depth + 1))

print("---- ALL NODES ----", flush=True)
for depth, title, url, crumbs, threads, subs in nodes:
    print(f"{depth}\t{title}\t{url}\t{threads}\t{subs}\t{crumbs}", flush=True)

print("---- MEMPHIS ----", flush=True)
for depth, title, url, crumbs, threads, subs in nodes:
    if "memphis" in (title + " " + crumbs).lower():
        print(
            f"MEMPHIS d={depth} threads={threads} subs={subs} | {title} | {url} | {crumbs}",
            flush=True,
        )
