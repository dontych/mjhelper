import importlib.util
from bs4 import BeautifulSoup

spec = importlib.util.spec_from_file_location("c", "collector/collector.py")
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

BASE = "https://forum.majestic-rp.ru"
session = m.build_session()


def get(url):
    try:
        html = m.get(session, url)
        print(f"OK {url} len={len(html)}", flush=True)
        return html
    except Exception as e:  # noqa: BLE001
        print(f"ERR {url} {e}", flush=True)
        return ""


root = get(BASE + "/")
if root:
    soup = BeautifulSoup(root, "html.parser")
    print("---- root headings with categories ----", flush=True)
    for h in soup.select("h2, h3"):
        text = " ".join(h.get_text(" ", strip=True).split())
        if not text:
            continue
        block = h.find_parent(class_="block") or h.parent
        cats = []
        if block:
            for a in block.select('a[href*="/categories/"]'):
                href = a.get("href", "")
                t = " ".join(a.get_text(" ", strip=True).split())
                if href not in [c[0] for c in cats]:
                    cats.append((href, t))
        if cats:
            print(f"H: {text} :: {cats}", flush=True)

for cid in ["1465", "1466", "1463", "1399", "1400", "1397"]:
    url = f"{BASE}/categories/gosudarstvennyye-organizatsii.{cid}/"
    html = get(url)
    if not html:
        continue
    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    print("TITLE:", h1.get_text(" ", strip=True) if h1 else "?", flush=True)
    print("CRUMBS:", " > ".join(a.get_text(" ", strip=True) for a in soup.select(".p-breadcrumbs a")), flush=True)
    print("-- forums --", flush=True)
    seen = set()
    for a in soup.select('a[href*="/forums/"]'):
        href = a.get("href", "")
        t = " ".join(a.get_text(" ", strip=True).split())
        if not t or "/mark-read" in href or "/watch" in href or "index.rss" in href:
            continue
        if href not in seen:
            seen.add(href)
            print(f"  {href} | {t[:100]}", flush=True)
    print("-- threads --", flush=True)
    seen = set()
    for a in soup.select('a[href*="/threads/"]'):
        href = a.get("href", "")
        t = " ".join(a.get_text(" ", strip=True).split())
        if not t or href.endswith("/latest"):
            continue
        if href not in seen:
            seen.add(href)
            print(f"  {href} | {t[:100]}", flush=True)

# Memphis gov forum clusters: print breadcrumbs for a few candidates.
for fid in ["government.1470", "zakonodatel-naya-baza.1471", "zakonodatel-naya-vlast.1499", "government.1404", "zakonodatel-naya-baza.1405", "zakonodatel-naya-vlast.1432"]:
    url = f"{BASE}/forums/{fid}/"
    html = get(url)
    if not html:
        continue
    soup = BeautifulSoup(html, "html.parser")
    h1 = soup.select_one("h1.p-title-value")
    print("F TITLE:", h1.get_text(" ", strip=True) if h1 else "?", flush=True)
    print("F CRUMBS:", " > ".join(a.get_text(" ", strip=True) for a in soup.select(".p-breadcrumbs a")), flush=True)
    print("F THREADS:", [(" ".join(a.get_text(" ", strip=True).split()), a.get("href")) for a in soup.select('a[href*="/threads/"]') if a.get_text(strip=True) and not a.get("href", "").endswith("/latest")][:6], flush=True)
