import importlib.util
from bs4 import BeautifulSoup

spec = importlib.util.spec_from_file_location("c", "collector/collector.py")
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

BASE = "https://forum.majestic-rp.ru"
session = m.build_session()

for url in [
    BASE + "/forums/zakonodatel-naya-baza.1471/",
    BASE + "/forums/government.1470/",
    BASE + "/forums/politicheskaya-zhizn-shtata.1498/",
    BASE + "/forums/memphis.1523/",
]:
    print("=" * 100, flush=True)
    print("URL", url, flush=True)
    try:
        html = m.get(session, url)
    except Exception as e:  # noqa: BLE001
        print("ERR", e, flush=True)
        continue
    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    print("TITLE:", h1.get_text(" ", strip=True) if h1 else "?", flush=True)
    print("CRUMBS:", " > ".join(a.get_text(" ", strip=True) for a in soup.select(".p-breadcrumbs a")), flush=True)
    threads, seen = [], set()
    for a in soup.select('a[href*="/threads/"]'):
        href = a.get("href", "")
        text = " ".join(a.get_text(" ", strip=True).split())
        if not text or href.endswith("/latest") or href.endswith("/unread"):
            continue
        if "/post-" in href:
            href = href.split("/post-")[0]
        href = href.rstrip("/")
        if href in seen:
            continue
        seen.add(href)
        threads.append((text, href))
    print("THREAD COUNT:", len(threads), flush=True)
    for text, href in threads:
        print(f"  {href} | {text[:110]}", flush=True)
    print("PAGE LINKS:", [a.get("href") for a in soup.select('a[href*="page-"]')][:20], flush=True)
