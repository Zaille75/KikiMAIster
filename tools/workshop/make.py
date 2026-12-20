"""Builds the Steam Workshop upload folder (dist/workshop/): content, preview, item .vdf files and Publier.bat. The folder
is copied as is to C:\\KikiMAIster-workshop on the Windows PC (SteamCMD needs absolute paths).
Since 1.1.0 one build runs on both game branches: one item, "KikiMAIster" (the former beta item, "beta" id). The old
"default branch" item (3832592056) was made invisible by Zaille75 on 2026-11-03 (no subscribers) and is no longer updated.
Run after ./build.sh release. Usage: python3 tools/workshop/make.py "<change note>"
"""
import json, os, shutil, sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
OUT = os.path.join(ROOT, "dist", "workshop")
WIN = "C:\\KikiMAIster-workshop"
APPID = "2868840"
IDS = os.path.join(os.path.dirname(os.path.abspath(__file__)), "published_ids.json")  # filled after the first upload

# Key (as in published_ids.json): title, English and French lines put in the description.
ITEMS = {
    "beta": ("KikiMAIster - Solo and Co-op stats",  # renamed on Steam by Zaille75 (2026-11-06)
             "Works on both game branches: beta v0.115.0 (the Fool, Blitz, Dread) and default v0.111.1. "
             "Version 1.2.8 fixes attacks staying in the play queue without being played (1.2.6 and 1.2.7) and Neow relics "
             "that cost HP (Forces précaires, Cataplasme) stopping half-way. "
             "Version 1.2.7 follows the beta's v0.114 / v0.115 update: damage, kills and damage prevented are counted once again "
             "(the game now works each hit out before applying it), Dur à cuire's cut counts in Excédent, and the Fool's mistakes "
             "follow the reworked cards (melodies lost by Cadence régulière, Bouclier harmonique, Accord violent, Antipathie, Vers Ki); "
             "Orchestre counts as energy given, Catastrophe with an empty draw pile is a mistake.",
             "Marche sur les deux branches du jeu : bêta v0.115.0 (l'Insensé, Blitz, Dread) et par défaut v0.111.1. "
             "La version 1.2.8 corrige les attaques qui restaient dans la file sans être jouées (1.2.6 et 1.2.7) et les reliques de Neow "
             "qui coûtent des PV (Forces précaires, Cataplasme) arrêtées à mi-chemin. "
             "La version 1.2.7 suit la mise à jour v0.114 / v0.115 de la bêta : dégâts, éliminations et dégâts évités sont de nouveau "
             "comptés une seule fois (le jeu calcule maintenant chaque coup avant de l'appliquer), ce que Dur à cuire arrête compte dans "
             "l'Excédent, et les erreurs de l'Insensé suivent les cartes retravaillées (mélodies perdues par Cadence régulière, Bouclier "
             "harmonique, Accord violent, Antipathie, Vers Ki) ; Orchestre compte comme énergie donnée, Catastrophe jouée pioche vide "
             "est une erreur."),
}


def q(text):
    """A VDF string value: backslashes and quotes escaped."""
    return '"' + text.replace("\\", "\\\\").replace('"', '\\"') + '"'


def main():
    note = sys.argv[1] if len(sys.argv) > 1 else ""
    ids = json.load(open(IDS)) if os.path.exists(IDS) else {}
    template = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "description.bbcode"), encoding="utf-8").read()
    shutil.rmtree(OUT, ignore_errors=True)
    os.makedirs(OUT)
    shutil.copy(os.path.join(ROOT, "docs", "images", "icon.png"), os.path.join(OUT, "preview.png"))
    for branch, (title, en, fr) in ITEMS.items():
        src = os.path.join(ROOT, "dist", "KikiMAIster")
        manifest = json.load(open(os.path.join(src, "KikiMAIster.json")))
        shutil.copytree(src, os.path.join(OUT, branch, "content", "KikiMAIster"))
        desc = template.replace("{BRANCH_EN}", en).replace("{BRANCH_FR}", fr)
        fields = [("appid", APPID), ("publishedfileid", str(ids.get(branch, 0))),
                  ("contentfolder", f"{WIN}\\{branch}\\content"), ("previewfile", f"{WIN}\\preview.png"),
                  ("visibility", "2" if branch not in ids else None),  # hidden at creation; later uploads keep it
                  ("title", title), ("description", desc), ("changenote", f"{manifest['version']}: {note}".strip(": "))]
        body = "".join(f"\t{q(k)}\t{q(v)}\n" for k, v in fields if v is not None)
        with open(os.path.join(OUT, f"{branch}.vdf"), "w", encoding="utf-8", newline="\r\n") as f:
            f.write('"workshopitem"\n{\n' + body + "}\n")
        print(f"{branch}: {title} v{manifest['version']} (publishedfileid {ids.get(branch, 0)})")
    # 1.2.8 (Zaille75): SteamCMD logging into the same account as the running Steam client broke the client (cloud sync errors,
    # games not launching) until Steam was restarted. The script now quits Steam, uploads, then starts Steam again; the Steam
    # account name is asked once and kept in %LOCALAPPDATA%\KikiMAIster-steam-account.txt (outside the folder scp overwrites).
    bat = r"""@echo off
setlocal
set ACCOUNTFILE=%LOCALAPPDATA%\KikiMAIster-steam-account.txt
if exist "%ACCOUNTFILE%" (set /p STEAMUSER=<"%ACCOUNTFILE%") else (
    set /p STEAMUSER=Compte Steam : 
)
if not defined STEAMUSER (echo Pas de compte Steam. & pause & exit /b 1)
if not exist "%ACCOUNTFILE%" (>"%ACCOUNTFILE%" echo %STEAMUSER%)

set STEAMEXE=
for /f "tokens=2,*" %%a in ('reg query "HKCU\Software\Valve\Steam" /v SteamExe 2^>nul') do set "STEAMEXE=%%b"
if not defined STEAMEXE set "STEAMEXE=C:\Program Files (x86)\Steam\steam.exe"
set "STEAMEXE=%STEAMEXE:/=\%"

tasklist /fi "imagename eq steam.exe" | find /i "steam.exe" >nul
if errorlevel 1 goto upload
echo Fermeture de Steam...
"%STEAMEXE%" -shutdown
set /a WAITED=0
:wait
timeout /t 2 /nobreak >nul
set /a WAITED+=2
tasklist /fi "imagename eq steam.exe" | find /i "steam.exe" >nul
if errorlevel 1 goto upload
if %WAITED% lss 60 goto wait
echo Steam ne se ferme pas : fermeture forcee.
taskkill /im steam.exe /f >nul 2>&1
timeout /t 3 /nobreak >nul

:upload
echo Envoi sur le Workshop...
C:\steamcmd\steamcmd.exe +login %STEAMUSER% +workshop_build_item "WINDIR\beta.vdf" +quit
set RESULT=%errorlevel%

echo Relance de Steam...
start "" "%STEAMEXE%"
echo.
if not "%RESULT%"=="0" (
    echo ECHEC de l'envoi ^(code %RESULT%^). Montre cette fenetre a Claude.
    pause
    exit /b %RESULT%
)
echo Termine. Dis a Claude que c'est publie : il verifie la page Steam.
timeout /t 20
""".replace("WINDIR", WIN)
    with open(os.path.join(OUT, "Publier.bat"), "w", encoding="ascii", newline="\r\n") as f:
        f.write(bat)
    print("Ready:", OUT)


main()
