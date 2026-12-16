import re
import importlib.util
from bs4 import BeautifulSoup

spec = importlib.util.spec_from_file_location('c', 'collector/collector.py')
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)


def show(url, deep=False):
    print('=' * 90)
    print('URL:', url)
    try:
        html = m.get(SESSION, url)
    except Exception as e:
        print('ERROR:', e)
        return None
    print('len:', len(html))
    soup = BeautifulSoup(html, 'html.parser')
    title = soup.select_one('h1.p-title-value')
    print('title:', title.get_text(' ', strip=True) if title else '?')
    print('breadcrumbs:', ' > '.join(a.get_text(' ', strip=True) for a in soup.select('.p-breadcrumbs a')))
    desc = soup.select_one('.p-description')
    if desc:
        print('desc:', desc.get_text(' ', strip=True)[:300])

    print('-- forum links --')
    seen = set()
    for a in soup.select('a[href*="/forums/"]'):
        href = a.get('href', '')
        text = ' '.join(a.get_text(' ', strip=True).split())
        if text and href not in seen:
            seen.add(href)
            print(href, '|', text[:100])
    print('-- thread links --')
    seen = set()
    for a in soup.select('a[href*="/threads/"]'):
        href = a.get('href', '')
        text = ' '.join(a.get_text(' ', strip=True).split())
        if text and href not in seen:
            seen.add(href)
            print(href, '|', text[:100])
    if deep:
        print('-- node titles --')
        for node in soup.select('.node'):
            title_node = node.select_one('.node-title')
            if title_node:
                print(title_node.get_text(' ', strip=True))
    return html


SESSION = m.build_session()
show('https://forum.majestic-rp.ru/forums/memphis.1523/', deep=True)

for url in m.SOURCES:
    show(url)

# Внутренности темы с законами: какие изображения и разметка.
for url in [
    'https://forum.majestic-rp.ru/threads/ugolovnyi-kodeks.3737012',
    'https://forum.majestic-rp.ru/threads/konstitutsiya-shtata-san-andreas.3736951',
]:
    print('=' * 90)
    print('THREAD:', url)
    try:
        html = m.get(SESSION, url)
    except Exception as e:
        print('ERROR:', e)
        continue
    soup = BeautifulSoup(html, 'html.parser')
    print('title:', soup.select_one('h1.p-title-value').get_text(' ', strip=True))
    print('breadcrumbs:', ' > '.join(a.get_text(' ', strip=True) for a in soup.select('.p-breadcrumbs a')))
    body = soup.select_one('.message-body .bbWrapper')
    if body:
        imgs = body.select('img')
        print('images:', len(imgs))
        for img in imgs[:40]:
            print(' img:', img.get('src'), '| data-src:', img.get('data-src'), '| class:', img.get('class'))
        print('body sample:', body.get_text(' ', strip=True)[:500])
