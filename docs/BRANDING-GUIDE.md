# Créer sa marque

Pas à pas pour distribuer la plateforme sous votre nom. La référence de chaque champ est dans `WHITE-LABEL.md`.

La marque se règle à **deux endroits** :

| | Marque du serveur | Marque des agents |
|---|---|---|
| Fichier | `branding/<marque>/brand.json` et ses images | `branding/<marque>/agent-brand.json` et `tray.ico` |
| Ce qu'elle change | Interface, e-mails, notifications | Nom du service, dossiers, binaire, MSI, icône de la barre des tâches |
| Quand | **À l'exécution**, modifiable à tout moment | **À la construction**, définitive pour un parc installé |
| Image Docker | La même pour toutes les marques | Sans objet |

Si seule l'interface compte, l'étape 2 suffit, ou même l'écran Administration > Marque.

Le dossier [`branding/demo/`](../branding/demo/) contient une marque fictive complète, « Exemple Sauvegarde », contrôlée par la CI. Elle sert de point de départ dans ce guide.

> **Ce qui a été vérifié (10d-2)** avec cette marque : serveur à ses couleurs, archives `linux-x64`, `linux-arm64` et `win-x64`, signature `minisign`, agent Linux x64 installé et connecté (sans systemd). Le **MSI** se construit seulement sous Windows : il reste à produire et à installer.

## 1. Préparer les éléments

- un **nom de produit** et un **nom technique** en minuscules (`exemple-sauvegarde`) ;
- deux logos SVG, pour fond clair et pour fond sombre ;
- une icône PNG carrée de 512 px, un `favicon.ico` et un `tray.ico` (16 à 256 px) ;
- une couleur d'accent, avec un texte lisible par-dessus (contraste de 4,5:1 au moins : aucun contrôle n'est fait pour vous) ;
- les liens d'assistance, de mentions légales et de documentation.

Copiez l'exemple :

```bash
cp -r branding/demo branding/acme
```

N'utilisez que des éléments dont vous avez les droits. Gardez la licence MIT et les licences des composants : changer de marque ne les retire pas.

## 2. La marque du serveur

Modifiez `branding/acme/brand.json` et remplacez les images. Limites : 512 Kio par image (PNG, WebP, ICO ou SVG), couleurs en `#RRGGBB`, arrondi de 0 à 60 px.

Pour l'appliquer à une installation, copiez **le contenu** du dossier de marque dans `branding/`, à côté de `docker-compose.yml`, puis montez-le avec un `docker-compose.override.yml` :

```yaml
services:
  server:
    volumes:
      - ./branding:/app/branding:ro
```

```bash
docker compose up -d
curl -sk https://<serveur>:8443/api/v1/branding
```

La réponse doit contenir votre nom. Une valeur réglée dans Administration > Marque est enregistrée en base et **passe devant** le fichier : le bouton « Rétablir la marque par défaut » de cet écran rend la main au fichier.

Contrôlez à l'œil, en clair et en sombre : page de connexion, tableau de bord, onglet du navigateur, e-mail de test, puis l'interface en anglais.

## 3. La marque des agents

Modifiez `branding/acme/agent-brand.json` :

| Champ | À savoir |
|---|---|
| `serviceName`, `binaryName` | Minuscules, chiffres et tirets |
| `linuxInstallDir`, `linuxConfigDir`, `linuxDataDir` | Chemins absolus, propres à la marque |
| `windowsCompany`, `windowsProductName` | Donnent les dossiers sous `ProgramData` et `Program Files` |
| `trayName`, `trayAccent`, `trayIcon` | Client de la barre des tâches |
| `msiUpgradeCode` | **Un GUID neuf** : ne gardez jamais celui de l'exemple |
| `updatePublicKey` | Étape 4 ; sans elle, aucune mise à jour à distance |

```powershell
[guid]::NewGuid().ToString().ToUpper()
```

**Ne changez plus ces valeurs une fois des agents installés.** Un autre nom de service, un autre dossier ou un autre `msiUpgradeCode` donnerait un second agent à côté du premier au lieu d'une mise à jour.

Deux marques ne doivent partager ni service, ni dossier, ni GUID. Un test de la CI le contrôle pour toutes les marques du dépôt.

## 4. La clé de mise à jour

Sur une machine **hors ligne** :

```bash
minisign -G -p acme.pub -s acme.key
```

Copiez la deuxième ligne de `acme.pub` (elle commence par `RW`) dans `updatePublicKey`. **`acme.key` et son mot de passe ne vont jamais dans le dépôt, la CI, une conversation ni sur le serveur.** Gardez-en une copie hors ligne : sans elle, il faut mettre à jour chaque machine à la main (`OPERATIONS.md`, « Clé de signature des mises à jour »).

## 5. Construire

### Avec GitHub Actions

Sur votre fork, marque fusionnée dans `main` :

1. **Essai** : Actions > Release > Run workflow, avec une version et la marque `acme`. Les paquets Linux, Windows et les MSI sont déposés en artefacts du run, rien n'est publié.
2. **Publication** : créez la variable de dépôt `RELEASE_BRAND` (`acme`), puis suivez `DEPLOYMENT.md`, « Publication d'une release ».

### Sur votre poste

SDK .NET 10 sous Linux, avec `zip` pour le paquet Windows :

```bash
for rid in linux-x64 linux-arm64 win-x64; do
  deploy/agent/package.sh "$rid" artifacts --brand acme --version 1.0.0
done
```

Le MSI, sous Windows :

```powershell
.\installer\windows\build-msi.ps1 -BrandFile branding\acme\agent-brand.json -Version 1.0.0 -OutputDir artifacts\msi
```

Sans certificat Authenticode à votre nom, le MSI n'est pas signé et Windows avertit à l'installation (`DEPLOYMENT.md`, « Signature Authenticode »).

## 6. Vérifier avant de distribuer

Sur une machine d'essai de chaque système :

- [ ] Aucune trace de l'ancien nom dans l'archive extraite : `grep -ri backuphub install.sh *.service` ne renvoie rien (ce nom reste normal dans le code et les journaux techniques).
- [ ] L'agent s'installe, s'enrôle et passe « en ligne ».
- [ ] `systemctl status <serviceName>` ou le gestionnaire de services de Windows montre votre nom.
- [ ] Windows : dialogues du MSI, « Applications installées », icône et fenêtre de la barre des tâches.
- [ ] Une sauvegarde, puis une restauration.
- [ ] La désinstallation retire le service.
- [ ] Une mise à jour à distance vers une version suivante signée, une fois la clé en place.

## En cas d'erreur

| Symptôme | Cause |
|---|---|
| La construction échoue en nommant un champ | Valeur hors motif, ou champ inconnu dans `agent-brand.json` |
| `msiUpgradeCode` réclamé | Champ obligatoire pour un MSI |
| L'interface garde l'ancien nom | Surcharge enregistrée dans Administration > Marque, ou dossier non monté |
| Image refusée | Plus de 512 Kio, format non reconnu, ou SVG avec DTD |
| L'agent refuse toute mise à jour | Construit sans `updatePublicKey`, ou paquet signé par une autre clé |
