"""Build a standalone copy of the launcher page with pywebview stubbed, so the achievements
tab can be exercised in headless Chrome. The payload is the real save, shaped exactly as
Api.achievements() returns it."""
import sys, json, struct, os

src, dst = sys.argv[1], sys.argv[2]
# harness.js sits beside THIS script, not beside the output page — resolving it against the output
# directory silently picked up a stale copy and ran the old assertions
here = os.path.dirname(os.path.abspath(__file__))
d = open(os.path.expanduser('~/Saved Games/Eidos/Mini Ninjas/playerprofiles.bin'), 'rb').read()
o = 0x00c1c
I = lambda a: struct.unpack_from('<i', d, o + a)[0]
F = lambda a, n: sum(1 for i in range(n) if d[o + a + i])

tbl = [
    ("ePLATINUM", "Platinum", "platinum", "Unlock every other achievement", "star"),
    ("eOFFYOUGO", "Off You Go", "bronze", "Complete basic training", "scroll"),
    ("eFOUNDFUTO", "Found Futo", "bronze", "Find Futo", "ninja"),
    ("eFREEDSUZUME", "Found Suzume", "bronze", "Find and free Suzume", "ninja"),
    ("eFREEDSHUN", "Found Shun", "bronze", "Find and free Shun", "ninja"),
    ("eFREEDKUNOICHI", "Found Kunoichi", "bronze", "Find and free Kunoichi", "ninja"),
    ("eFREEDTORA", "Found Tora", "bronze", "Find and free Tora", "ninja"),
    ("eLOSTANDFOUND", "Lost and Found", "silver", "Retrieve all five missing ninja", "ninja"),
    ("eOFFTHERICHTERSCALE", "Off the Richter Scale", "bronze", "Defeat the boss Lumbering Fool", "boss"),
    ("eSMELLYOULATER", "Smell You Later", "bronze", "Defeat the boss Windy Pants", "boss"),
    ("eTRIPPEDANDFELL", "Tripped and Fell", "silver", "Defeat the boss Timid Swimmer", "boss"),
    ("eCRASHLANDING", "Crash Landing", "silver", "Defeat the boss Screeching Owl", "boss"),
    ("eRESTOREBALANCE", "Restore Balance", "silver", "Defeat the Evil Samurai Warlord", "boss"),
    ("eANIMALFRIEND", "Animal Friend", "gold", "Free all caged animals", "paw"),
    ("eTREEHUGGER", "Tree Hugger", "bronze", "Shake 15 trees", "leaf"),
    ("eSAGEOFPHILOSOPHY", "Sage of Philosophy", "silver", "Reach the level cap", "scroll"),
    ("eAVALANCHE", "Avalanche", "bronze", "Defeat an enemy as a snowball", "paw"),
    ("eSMOOTHSAILING", "Smooth Sailing", "bronze", "Raft the Great River Canyon without a mishap", "wave"),
    ("eLITTLENINJA", "Little Ninja", "gold", "Complete the game on easy or medium", "star"),
    ("eHARDLITTLENINJA", "Hard Little Ninja", "gold", "Complete the game on hard", "star"),
    ("eBOWBEFOREME", "Bow Before Me", "bronze", "Defeat 50 enemies with the bow", "bow"),
    ("eSTOPFUTOTIME", "Stop! Futo Time!", "silver", "Use Futo in combat on every level", "hammer"),
    ("eEATMYDUST", "Eat My Dust", "bronze", "Travel far at full gallop", "paw"),
    ("ePIEDPIPER", "Pied Piper", "bronze", "Make 50 enemies dance", "note"),
    ("ePOKER", "Poker", "bronze", "Defeat 30 spearmen with the spear", "spear"),
    ("eDONTBLAMEIT", "Don't Blame it on the Sunshine", "bronze",
     "Bring sunshine to all the denizens of the graveyard", "sun"),
    ("eNOCHEAPTRICKS", "No Conjurer of Cheap Tricks", "bronze", "Spend 1500 Ki on Kuji magic", "spark"),
    ("eNOWYOUSEEME", "Now You See Me…", "silver", "Defeat 100 enemies with a stealth attack", "eye"),
    ("eBIGGUY", "Big Guy", "bronze", "Defeat a large one", "sword"),
    ("eBOARDOM", "Boardom", "bronze", "Defeat 10 enemies as the boar", "paw"),
    ("eBEARWITHME", "Bear With Me", "bronze", "Defeat 10 enemies as the bear", "paw"),
    ("eSILENTNINJA", "Silent Ninja", "gold", "Complete a level without being seen", "eye"),
    ("eCHYMIST", "Botanist", "silver", "Collect one of every ingredient", "flask"),
    ("eCOMPLETIST", "Completist", "gold", "Collect all Jizo statues", "statue"),
    ("eTENGUFRIEND", "Tengu Friend", "silver", "Complete every Wandering Tengu quest", "mask"),
    ("eSIGHTSEEING", "Sightseeing", "bronze", "Visit all temples", "temple"),
]

st = d[o + 324:o + 360]
earned = sum(1 for b in st if b)
prog = {
    "ePLATINUM": (earned, 36), "eBOWBEFOREME": (I(0), 50), "ePIEDPIPER": (I(172), 50),
    "ePOKER": (I(176), 30), "eNOCHEAPTRICKS": (I(180), 1500), "eNOWYOUSEEME": (I(184), 100),
    "eBOARDOM": (I(188), 10), "eBEARWITHME": (I(192), 10), "eTREEHUGGER": (I(316), 15),
    "eTENGUFRIEND": (I(320), 0), "eSTOPFUTOTIME": (F(104, 25), 25),
    "eSIGHTSEEING": (F(129, 25), 25), "eCHYMIST": (F(154, 12), 12),
}

items = []
for i, (en, ti, tr, de, gl) in enumerate(tbl):
    got = st[i] != 0
    have, need = prog.get(en, (0, 0))
    if got and need > 0 and have < need:
        have = need
    items.append({"Index": i, "name": en, "Title": ti, "Tier": tr, "Desc": de, "Glyph": gl,
                  "Earned": got, "Have": have, "Need": need})

# A 1x1 gif stands in for real artwork: pass --icons N to give the first N achievements one, so
# the <img> path, the drawn-badge path and the mixed case can all be exercised. --real <dir> loads
# the actual files instead, which is what proves the shipped artwork decodes and lays out.
GIF1PX = ("data:image/gif;base64,"
          "R0lGODlhAQABAIAAAP///wAAACwAAAAAAQABAAACAkQBADs=")
MIME = {'.png': 'image/png', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg',
        '.webp': 'image/webp', '.gif': 'image/gif'}
n_icons = 0
if '--icons' in sys.argv:
    n_icons = int(sys.argv[sys.argv.index('--icons') + 1])
real = {}
if '--real' in sys.argv:
    import base64
    rd = sys.argv[sys.argv.index('--real') + 1]
    for fn in os.listdir(rd):
        stem, ext = os.path.splitext(fn)
        if ext.lower() not in MIME:
            continue
        with open(os.path.join(rd, fn), 'rb') as fh:
            real[stem] = ('data:' + MIME[ext.lower()] + ';base64,'
                          + base64.b64encode(fh.read()).decode())
    print('loaded %d real icon(s) from %s' % (len(real), rd))
for i, it in enumerate(items):
    it["icon"] = real.get(it["name"]) or (GIF1PX if i < n_icons else None)

# achievements are per save slot, so the payload carries the slot table the picker renders from
slots = [
    {"Index": 0, "Name": "SLOT 1", "Empty": False, "Earned": 23, "played": "2026-10-21 22:38"},
    {"Index": 1, "Name": "SLOT 6", "Empty": False, "Earned": 2, "played": "2026-11-02 22:15"},
    {"Index": 2, "Name": "Empty", "Empty": True, "Earned": 0, "played": None},
]
payload = {"ok": True, "note": None, "save": "X", "total": 35,
           "slot": 0, "slots": slots,
           "icon_dir": "X", "icons_found": n_icons + len(real),
           "earned": sum(1 for a in items if a["Earned"] and a["name"] != "ePLATINUM"),
           "items": items}

harness = open(os.path.join(here, 'harness.js'), encoding='utf-8').read()
html = open(src, encoding='utf-8').read()
blob = '<script>\nvar ACHV_PAYLOAD = ' + json.dumps(payload) + ';\n' + harness + '\n</script>\n'
assert '</body>' in html, 'no </body> in the page'
open(dst, 'w', encoding='utf-8').write(html.replace('</body>', blob + '</body>'))
print('harness written ->', dst)
