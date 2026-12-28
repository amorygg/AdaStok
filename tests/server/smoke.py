"""Uses a running AdaStok server the way a new shop does, through its real address.

create <file>  signs up, confirms the email, creates a business, turns on two-step sign-in and brings in opening stock.
verify <file>  signs in again with what create wrote to the file and expects the same stock.
"""
import base64, hashlib, hmac, html.parser, http.cookiejar, json, re, ssl, struct, sys, time, urllib.parse, urllib.request, uuid

BASE, MAIL = "https://localhost", "http://localhost:8025"
PASSWORD = "sepeda biru di teras"


class Forms(html.parser.HTMLParser):
    def __init__(self, text):
        super().__init__()
        self.forms, self.select = [], None
        self.feed(text)

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        if tag == "form":
            self.forms.append((a.get("action", ""), {}))
        elif self.forms:
            fields = self.forms[-1][1]
            if tag == "input" and a.get("name") and not (a.get("type") in ("checkbox", "radio") and "checked" not in a) and a.get("type") != "file":
                fields[a["name"]] = a.get("value") or ""
            elif tag == "select":
                self.select = a.get("name")
                fields.setdefault(self.select, None)
            elif tag == "option" and self.select and (fields[self.select] is None or "selected" in a):
                fields[self.select] = a.get("value") or ""

    def handle_endtag(self, tag):
        if tag == "select":
            self.select = None


class Browser:
    def __init__(self):
        # The proxy signs its own certificate for localhost. Everywhere else it gets a public one.
        context = ssl._create_unverified_context()
        self.open = urllib.request.build_opener(urllib.request.HTTPSHandler(context=context), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar())).open
        self.path, self.html = "", ""

    def go(self, path, data=None, kind=None):
        request = urllib.request.Request(urllib.parse.urljoin(BASE, path), data, {"Accept-Language": "en", **({"Content-Type": kind} if kind else {})})
        try:
            response = self.open(request, timeout=30)
        except urllib.error.HTTPError as error:
            sys.exit(f"{error.code} on {path}\n{re.sub('<[^>]+>|\\s+', ' ', error.read().decode())[:600]}")
        self.path, self.html = urllib.parse.urlsplit(response.url).path, response.read().decode()

    def submit(self, ending, file=None, **typed):
        action, fields = next(f for f in Forms(self.html).forms if f[0].split("?")[0].endswith(ending))
        fields = {**{k: v or "" for k, v in fields.items()}, **typed}
        if file is None:
            return self.go(action, urllib.parse.urlencode(fields).encode(), "application/x-www-form-urlencoded")
        line = uuid.uuid4().hex
        parts = [f'--{line}\r\nContent-Disposition: form-data; name="{k}"\r\n\r\n{v}\r\n' for k, v in fields.items()]
        parts.append(f'--{line}\r\nContent-Disposition: form-data; name="File"; filename="stok.csv"\r\nContent-Type: text/csv\r\n\r\n{file}\r\n--{line}--\r\n')
        self.go(action, "".join(parts).encode(), f"multipart/form-data; boundary={line}")

    def expect(self, text):
        plain = re.sub(r"<[^>]+>|\s+", " ", self.html)
        if text not in re.sub(r"\s+", " ", plain):
            sys.exit(f"Expected '{text}' on {self.path}, found: {re.sub(chr(92) + 's+', ' ', plain)[:900]}")


def code(key):
    digest = hmac.new(base64.b32decode(key + "=" * (-len(key) % 8)), struct.pack(">Q", int(time.time()) // 30), hashlib.sha1).digest()
    at = digest[19] & 15
    return f"{(struct.unpack('>I', digest[at:at + 4])[0] & 0x7FFFFFFF) % 1000000:06d}"


def mailed_link(email):
    for _ in range(60):
        found = json.load(urllib.request.urlopen(f"{MAIL}/api/v1/search?query=" + urllib.parse.quote(f'to:"{email}"')))["messages"]
        if found:
            text = json.load(urllib.request.urlopen(f"{MAIL}/api/v1/message/{found[0]['ID']}"))["Text"]
            return re.search(r"https?://\S+", text).group()
        time.sleep(1)
    sys.exit("The confirmation email never came.")


def create(path):
    name = path.rsplit("/", 1)[-1].split(".")[0]
    b, email = Browser(), f"{name}-{uuid.uuid4().hex[:8]}@example.test"
    b.go("/register")
    b.submit("/register", Name="Ani Lestari", Email=email, Password=PASSWORD)
    link = mailed_link(email)
    assert link.startswith(BASE + "/confirm-email?"), link
    b.go(link)
    b.go("/sign-in")
    b.submit("/sign-in", Email=email, Password=PASSWORD)
    b.go("/businesses/new")
    b.submit("/businesses/new", Name=f"Toko {name}", template="retail", SiteName="Toko Jakarta", SiteCode="JKT")
    key = re.search(r"<code>([^<]+)</code>", b.html).group(1).replace(" ", "").upper()
    b.submit("/account/two-step", Code=code(key))
    b.expect("Save your recovery codes")
    b.go("/businesses")
    business = re.search(r'href="(/b/[0-9a-f-]{36})', b.html).group(1)
    b.go(business + "/catalog/new")
    b.submit("/catalog/new", Name="Baterai AA", Code="AA-01", PackLabel="Dus", PackFactor="12", PackCode="001200")
    b.expect("1 Dus = 12 pieces")
    b.go(business + "/imports/new")
    b.submit("/imports/new", file="Kode,Qty,Satuan\nAA-01,10,Dus\n")
    b.submit("/columns")
    b.submit("/save")
    b.submit("/post")
    b.go(business + "/stock?find=001200")
    b.expect("120 pieces available")
    json.dump({"email": email, "key": key, "business": business}, open(path, "w"))
    print(f"{name}: signed up, confirmed by email, 120 pieces in stock")


def verify(path):
    who, b = json.load(open(path)), Browser()
    b.go("/sign-in")
    b.submit("/sign-in", Email=who["email"], Password=PASSWORD)
    b.submit("/sign-in/code", Code=code(who["key"]))
    b.go(who["business"] + "/stock?find=001200")
    b.expect("120 pieces available")
    print(f"{path}: signed in with the second step, 120 pieces in stock")


{"create": create, "verify": verify}[sys.argv[1]](sys.argv[2])
