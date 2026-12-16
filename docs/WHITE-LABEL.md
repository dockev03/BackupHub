# Marque blanche

Couvre W01 à W06 et F46. Pas à pas pour créer sa marque : `BRANDING-GUIDE.md`. Modèle retenu : **une instance = un propriétaire** (ADR-0009). Toute personne peut installer BackupHub sous sa propre marque ; une instance ne sert qu'une marque.

## Ce qui est personnalisable

| Élément | Où | Quand |
|---|---|---|
| Nom du produit, slogan | `brand.json` / écran Administration > Marque | Exécution |
| Logo clair, logo sombre, icône carrée, favicon | Dossier de marque / upload dans l'UI | Exécution |
| Couleur d'accent, couleurs d'état, rayon des bordures, polices | Design tokens dans `brand.json` | Exécution |
| Pied de page, mentions légales, lien support, e-mail support | `brand.json` | Exécution |
| Langue par défaut | `brand.json` | Exécution |
| Modèles d'e-mails et de notifications (W03) | API `/api/v1/notifications/templates` (08b-1, éditeur en 08b-3) : un modèle Fluid par événement, langue et type de canal ; par défaut, les modèles embarqués avec nom et couleur de la marque, en français et en anglais (`docs/NOTIFICATIONS.md`) | Exécution |
| Nom du service agent, nom affiché, dossiers d'installation, nom du binaire | Fichier de marque agent | **Construction** |
| Nom, icône et textes du client Windows et de l'installeur MSI | Fichier de marque agent | **Construction** |
| Identifiant de bundle, icône et nom de l'agent et du client macOS, `.pkg` (prévu, phase 11) | Fichier de marque agent | **Construction** |
| Nom, icône, écran de lancement, identifiants `applicationId` / `Bundle ID`, clés de signature des apps mobiles (prévu, phases 12 et 13) | `mobile-brand.json` | **Construction** |

Les éléments « Construction » ne peuvent pas changer à l'exécution (noms de service, chemins, ressources d'un exécutable signé). Ils sont produits par le pipeline de build à partir d'un fichier de marque.

## Format `brand.json`

```json
{
  "productName": "BackupHub",
  "tagline": "Sauvegardes centralisées",
  "defaultLocale": "fr",
  "logos": {
    "light": "logo-light.svg",
    "dark": "logo-dark.svg",
    "icon": "icon.png",
    "favicon": "favicon.ico"
  },
  "theme": {
    "accent": "#F26A2E",
    "accentSecondary": "#FF8A4C",
    "accentSoft": "#FFE4D6",
    "accentForeground": "#FFFFFF",
    "radius": "26px",
    "defaultTheme": "light",
    "fontSans": "Plus Jakarta Sans",
    "fontMono": "JetBrains Mono"
  },
  "links": {
    "support": "",
    "legal": "",
    "documentation": ""
  },
  "supportEmail": "",
  "footer": ""
}
```

Les valeurs ci-dessus sont celles de la marque par défaut (`branding/default/`).

## Fonctionnement

### Serveur
- Ordre de résolution : surcharges enregistrées en base (écran Administration) > dossier monté `/app/branding` > marque par défaut embarquée.
- Endpoint **public** `GET /api/v1/branding` (nécessaire pour la page de connexion), contenant uniquement des informations publiques.
- Assets servis depuis `/branding/*` avec ETag et revalidation (`no-cache`), uniquement ceux de la marque active. Le dossier monté se règle par `BackupHub:Branding:Directory` (défaut `/app/branding`), la taille maximale d'une image par `BackupHub:Branding:MaxAssetBytes` (défaut 512 Kio).
- `IBrandProvider` injecté partout où un nom ou un lien de marque apparaît (e-mails, notifications, titres, en-têtes).
- Export et import de configuration (F45, 10a-2) : les surcharges enregistrées en base et les images téléversées font partie du fichier ; la fusion superpose les surcharges du fichier à celles de la cible, le remplacement ne garde que celles du fichier. Le dossier monté et la marque embarquée ne sont jamais exportés. La marque étant globale en v1, l'importer la change pour toute l'instance.

### Front
- Au démarrage, chargement de `/api/v1/branding`, puis injection de variables CSS sur `:root` (`--brand-accent`, `--brand-radius`...), dont dérivent les tokens du design system.
- Hook `useBrand()` pour le nom, les logos et les liens. Titre de page et favicon dynamiques.
- Composants shadcn/ui configurés pour consommer uniquement les variables CSS.

### Agent et client Windows (W04)

Fichier `branding/<marque>/agent-brand.json` lu par le build :

```json
{
  "serviceName": "backuphub-agent",
  "displayName": "BackupHub Agent",
  "binaryName": "backuphub-agent",
  "linuxInstallDir": "/opt/backuphub-agent",
  "linuxConfigDir": "/etc/backuphub-agent",
  "linuxDataDir": "/var/lib/backuphub-agent",
  "windowsCompany": "BackupHub",
  "windowsProductName": "BackupHub Agent",
  "trayName": "BackupHub",
  "trayIcon": "tray.ico",
  "msiUpgradeCode": "<GUID propre à chaque marque>",
  "updatePublicKey": "<clé publique minisign de la marque, RW...>"
}
```

Mise en œuvre (sous-étape 02c) :
- Le fichier est lu par `build/AgentBrand.props` et `build/AgentBrand.targets` (tâche MSBuild en ligne, sans paquet) : `-p:Brand=<marque>` choisit `branding/<marque>/agent-brand.json` (`default` par défaut), `-p:AgentBrandFile=<chemin>` un fichier quelconque. `binaryName` donne le nom de l'assembly (`<binaryName>` ou `<binaryName>.exe`), `windowsCompany`, `windowsProductName` et `displayName` les ressources de version.
- Les scripts d'installation et l'unité systemd sont **générés** depuis `deploy/agent/templates/` avec ces valeurs et les versions épinglées de `deploy/agent/tools.json` (`dotnet msbuild deploy/agent/Agent.Distribution.proj -p:Rid=<rid>`), ou en une commande avec `deploy/agent/package.sh <rid> <dossier> --brand <marque>`. L'unité s'appelle `<serviceName>.service`.
- Les dossiers Windows sont dérivés : `%ProgramFiles%\<windowsProductName>` pour les binaires, `%ProgramData%\<windowsCompany>` pour la configuration et les données.
- Ces valeurs finissent dans des scripts exécutés en root ou Administrateur : elles sont validées par motifs fermés (`serviceName` et `binaryName` en `[a-z][a-z0-9-]`, 2 à 41 caractères ; libellés en lettres, chiffres, espace, `.`, `_` et `-` ; dossiers Linux absolus normalisés sans espace ni `..`). Aucun guillemet, antislash, dollar, apostrophe inverse ni point-virgule ne passe. Une clé inconnue, manquante ou une valeur hors motif fait échouer la construction avant tout rendu. Les scripts rendus sont en ASCII pur.
- `trayName`, `trayIcon`, `trayAccent` et `msiUpgradeCode` sont facultatifs et validés. Depuis 09b-2, `trayIcon` (fichier voisin du fichier de marque, embarqué à la construction) est le logo et l'icône de la fenêtre d'état du client, et `trayAccent` (`#RRGGBB`, défaut `#F26A2E`) sa couleur d'accent, jamais utilisée pour un état. Depuis 09c, `trayName` nomme la valeur `Run` qui lance le client à l'ouverture de session (défaut : `windowsProductName`) et `msiUpgradeCode` est l'`UpgradeCode` du MSI : **obligatoire pour construire le MSI** et à ne jamais changer ensuite (sinon une nouvelle version s'installe à côté de l'ancienne au lieu de la mettre à niveau). Le client est publié sous le nom `<binaryName>-tray.exe` ; le MSI (`<binaryName>-<version>-win-x64-<culture>.msi`), ses dialogues (`[ProductName]`), son icône (`trayIcon`), le service et les dossiers suivent la marque (`installer/windows/build-msi.ps1 -BrandFile`).
- `updatePublicKey` et `updatePublicKeyNext` (10b-1, facultatifs) : clés publiques minisign qui signent les mises à jour de l'agent (F41, ADR-0011), soit la deuxième ligne du fichier `.pub` de `minisign -G` (`RW` suivi de 54 caractères base64). Elles sont embarquées dans l'agent à la construction (métadonnées de l'assembly). `updatePublicKeyNext` sert à la rotation : il exige `updatePublicKey` et doit en différer. **Un agent construit sans clé refuse toute mise à jour à distance** ; c'est le cas de la marque par défaut jusqu'à sa première release signée (10d-1). La clé secrète reste hors ligne, chez le propriétaire de la marque, jamais dans le dépôt ni sur le serveur.

Le workflow de release construit les paquets agents, les scripts d'installation et les MSI de la marque choisie (variable `RELEASE_BRAND`, ou marque saisie au lancement manuel). L'image serveur est la même pour toutes les marques : sa marque se règle à l'exécution.

## i18n (F46)

- Front : react-i18next, fichiers `src/web/src/locales/{fr,en}/*.json`.
- Serveur : fichiers JSON de ressources pour e-mails, notifications et messages d'erreur exposés.
- Un test CI vérifie que toutes les clés existent dans les deux langues.
- Les textes peuvent référencer le nom de marque par interpolation (`{{productName}}`), jamais en dur.

## Assistant de premier démarrage (W06)

Disponible tant qu'aucun administrateur n'existe, protégé par le jeton de setup des logs :

1. Langue.
2. Compte administrateur.
3. Enrôlement TOTP obligatoire.
4. URL publique de l'UI et nom d'hôte public du canal agents (pré-remplis, vérification de cohérence).
5. Marque : nom, logo, couleur d'accent (facultatif, modifiable plus tard).
6. Première destination Google Drive (facultatif).

L'assistant ouvre ensuite le tableau de bord.

## Sécurité des éléments de marque

- Logos : PNG, WebP, ICO, ou SVG. Les SVG sont **toujours** affichés via `<img>` (aucun script exécuté) et servis avec `Content-Security-Policy: sandbox` et `Content-Type: image/svg+xml`. Taille maximale configurable (défaut 512 Kio).
- Textes de marque échappés partout ; aucun HTML libre.
- Modèles d'e-mails : moteur Fluid, sans accès à des objets autres que le modèle de données fourni.
