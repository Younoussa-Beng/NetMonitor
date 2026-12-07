# NetMonitor

Petit moniteur réseau **flottant** pour Windows 10/11 : une fenêtre discrète, toujours visible, que tu places où tu veux et que tu caches d'un raccourci.

![Aperçu de NetMonitor (mode normal et mode compact)](docs/apercu.png)

## Ce qu'il affiche

- **Débit en temps réel** : descendant ↓ (bleu) et montant ↑ (orange), en Mb/s ou en Mo/s
- **Graphique** des 60 dernières secondes
- **Ping** (toutes les 2 s) et pastille d'état : vert = OK, jaune = ping > 100 ms ou pertes, orange = ping > 250 ms, rouge = pas de connexion
- **Consommation** : session, aujourd'hui, ce mois, plus un historique sur 30 jours et 12 mois
- **Infos de connexion** : nom (Ethernet / Wi-Fi + nom du réseau), IP locale, vitesse du lien, signal Wi-Fi, pertes de paquets
- **Test de débit** descendant (serveurs Cloudflare, 8 s maximum)

## Installation

Rien à installer : le script utilise le compilateur C# du .NET Framework 4, déjà présent dans Windows 10/11. Comme l'exe est créé sur ta machine, SmartScreen ne l'arrête pas.

```powershell
git clone https://github.com/Younoussa-Beng/NetMonitor.git
cd NetMonitor
.\Compiler.bat
```

Sans git : bouton **Code → Download ZIP**, dézippe, puis double-clic sur `Compiler.bat`.

`Compiler.bat` crée `NetMonitor.exe` puis le lance. Pour l'avoir en permanence : clic droit sur la fenêtre → **Démarrer avec Windows**.

## Utilisation

| Action | Comment |
|---|---|
| Déplacer | Clic gauche maintenu n'importe où (la fenêtre s'aimante aux bords) |
| Mode compact (une ligne) | Double-clic |
| Transparence | Molette de la souris sur la fenêtre |
| Cacher / afficher | **Ctrl+Alt+N**, ou clic sur l'icône près de l'horloge (Alt+F4 cache aussi) |
| Menu | Clic droit sur la fenêtre ou sur l'icône |

Le menu propose : toujours au premier plan, mode compact, unité de vitesse, opacité, choix de l'interface réseau, test de débit, historique de consommation, remise à zéro de la session, démarrage avec Windows, masquer, quitter.

## Bon à savoir

- La consommation n'est comptée **que pendant que NetMonitor tourne** (d'où l'option « Démarrer avec Windows »).
- En mode **Automatique**, seules les cartes qui mènent à Internet sont comptées. Les cartes virtuelles (WSL, Docker, Hyper-V, VPN…) sont ignorées pour ne pas compter deux fois le même trafic. Tu peux forcer une carte dans **Interface réseau**.
- Le test de débit télécharge au plus 300 Mo depuis `speed.cloudflare.com`. Ce trafic est compté dans la consommation.
- Le ping vise `1.1.1.1`. Si ton réseau bloque le ping (réseau d'entreprise), change `ping_hote` dans `parametres.ini` (par exemple l'adresse de ta box).
- Sous Windows 11 24H2, le nom du Wi-Fi et le signal peuvent ne pas s'afficher si la localisation est désactivée (exigence de Windows).

## Fichiers de données

Tout est dans `%APPDATA%\NetMonitor` :

| Fichier | Contenu |
|---|---|
| `parametres.ini` | Position, options, `ping_hote` |
| `consommation.csv` | Un total par jour (s'ouvre dans Excel) |
| `erreurs.log` | Créé seulement en cas de problème |

## Désinstaller

Décoche « Démarrer avec Windows », clique sur **Quitter**, puis supprime le dossier et `%APPDATA%\NetMonitor`.

## Technique

- Un seul fichier source, `NetMonitor.cs` : C# 5 et WinForms, sans aucune dépendance externe
- Compteurs : `NetworkInterface.GetIPStatistics()` (compteurs 64 bits de Windows)
- Une seule instance : relancer l'exe réaffiche la fenêtre existante
- Compatible écrans haute résolution (DPI), coins arrondis sous Windows 11

Compilation manuelle :

```bat
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /codepage:65001 /win32icon:NetMonitor.ico /resource:NetMonitor.ico,NetMonitor.ico /out:NetMonitor.exe NetMonitor.cs
```

## Licence

[MIT](LICENSE) : libre d'utiliser, de modifier et de redistribuer.
