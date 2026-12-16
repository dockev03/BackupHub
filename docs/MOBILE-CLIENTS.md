# Clients mobiles (Android et iOS)

> **Prévu (phases 12 et 13), pas encore développé.** Ce document est une spécification : aucune application mobile n'est disponible à ce jour.

Applications installées **hors des stores** (voir « Distribution »). Une seule base de code **.NET MAUI** (MIT) pour Android et iOS, partageant les contrats et modèles C# du projet (ADR-0013).

## Ce qu'un mobile n'est pas

Un téléphone n'est pas un serveur : le système suspend les applications en arrière-plan, limite l'accès aux fichiers et décide lui-même quand une tâche de fond s'exécute. Conséquences assumées :

| Capacité | Serveur / PC | Android | iOS |
|---|---|---|---|
| Connexion permanente au serveur | Oui | Non : synchronisation à chaque réveil | Non : synchronisation à chaque réveil |
| Navigation distante dans l'arborescence | Oui | **Non** (sources choisies sur le téléphone) | **Non** |
| Sources sauvegardables | Tout ce qui est dans les racines autorisées | Photos et vidéos (MediaStore), dossiers choisis par l'utilisateur ; tout le stockage partagé si l'accès « Tous les fichiers » est accordé | Photos et vidéos (PhotoKit), fichiers et dossiers choisis via l'app Fichiers |
| Heure d'exécution précise | Oui (cron) | Approximative (WorkManager) | **Non garantie** : iOS choisit le moment (en général la nuit, en charge) |
| Moteur | restic | restic (binaire natif embarqué) | à valider par spike (voir ADR-0013) |

L'UI centrale affiche les mobiles comme des agents de type **Mobile** : dernière synchronisation, dernière sauvegarde, batterie et réseau au moment du rapport, sans onglet « Fichiers ».

## Paramètres dans l'application

Écran de configuration, modifiable à tout moment :

| Paramètre | Détail |
|---|---|
| **URL du serveur** | `https://<ip-ou-domaine>:9443` |
| **Jeton d'enrôlement** | Saisie manuelle, ou **scan du QR code** affiché par l'assistant « Ajouter un agent » (contient URL, jeton et empreinte de la CA) |
| **Empreinte de la CA** | Pré-remplie par le QR code, sinon saisie et vérification visuelle |
| **Autoriser les données mobiles (4G/5G)** | Case à cocher, **désactivée par défaut** : sans elle, sauvegarde uniquement en Wi-Fi (et réseaux non limités) |
| **Uniquement en charge** | Case à cocher, **activée par défaut** |
| **Batterie minimale** | Si non branché : seuil sous lequel rien ne démarre (défaut 30 %) |
| **Sources** | Photos, vidéos, dossiers choisis |
| Langue | FR/EN, suit le système par défaut |

Ces préférences réseau et énergie sont **locales au téléphone** et remontées au serveur pour affichage. Le serveur ne peut pas les forcer : c'est l'utilisateur du téléphone qui décide de sa consommation de données.

Correspondance technique :
- Android : contraintes WorkManager `NetworkType.UNMETERED` (ou `CONNECTED` si 4G/5G autorisée) et `setRequiresCharging(true)` ; vérification supplémentaire au démarrage du transfert, arrêt propre si le réseau bascule en cellulaire.
- iOS : `BGProcessingTask` avec `requiresExternalPower` et `requiresNetworkConnectivity` ; transferts `URLSession` avec `allowsCellularAccess` / `allowsExpensiveNetworkAccess` à `false` si la 4G/5G n'est pas autorisée.

## Fonctionnement

1. **Enrôlement** : jeton + empreinte CA, génération d'une paire de clés dans le **Keystore Android** / **Keychain iOS** (non exportable quand la plateforme le permet), certificat client mTLS comme les autres agents.
2. **Synchronisation** à chaque réveil (tâche de fond, ouverture de l'app) : `MobileGateway.CheckIn` récupère jobs, sources et secrets du dépôt ; renvoie les résultats en attente.
3. **Sauvegarde** si les conditions locales sont réunies (réseau, charge, batterie) : uniquement les éléments nouveaux ou modifiés depuis le dernier succès.
4. **Rapport** : `ReportRun` avec statistiques, état réseau et batterie.
5. Bouton **« Sauvegarder maintenant »** dans l'app (respecte quand même la règle 4G/5G, avec possibilité de forcer une fois par confirmation).

Écran principal de l'app : état (à jour, en attente de Wi-Fi, en attente de charge, en cours, échec), dernière sauvegarde, nombre d'éléments protégés, prochaine tentative estimée. Style identique au design system (cartes arrondies, accent de marque).

## Distribution hors store

| Plateforme | Méthode | Contraintes |
|---|---|---|
| Android | **APK signé** téléchargé depuis le serveur BackupHub (page « Ajouter un agent ») ou la release GitHub | L'utilisateur autorise l'installation de sources inconnues. Mises à jour : notification dans l'app quand une nouvelle version signée est disponible |
| iOS | **Xcode avec un compte Apple gratuit** | Réinstallation nécessaire tous les **7 jours**, 3 apps maximum par appareil. Pratique pour tester, pas pour l'usage quotidien |
| iOS | **Compte Apple Developer** (payant, annuel) en distribution **ad hoc** | Appareils enregistrés par leur identifiant (100 par type et par an), profil valable un an |
| iOS | Compte Apple Developer + **TestFlight** | Lien d'invitation, builds valables 90 jours ; techniquement pas une publication sur l'App Store, mais passe par App Store Connect et une revue légère |

Recommandation : Android en APK ; iOS en ad hoc si un compte développeur est disponible. Les modalités Apple évoluent (notamment dans l'UE) : à revérifier au démarrage de la phase iOS.

## Marque blanche

Nom de l'app, icône, écran de lancement, couleurs, identifiant de paquet (`applicationId` Android, `Bundle ID` iOS) et clés de signature fournis par le fichier de marque de construction (`branding/<marque>/mobile-brand.json`).

## Critères de qualité

- Aucune sauvegarde ne démarre en 4G/5G si la case n'est pas cochée (test sur appareil réel avec Wi-Fi coupé).
- Aucune sauvegarde ne démarre hors charge si « Uniquement en charge » est coché.
- Une sauvegarde interrompue (perte du Wi-Fi, app tuée) reprend sans doublon ni corruption au réveil suivant.
- Clé privée et mot de passe du dépôt jamais lisibles hors du Keystore/Keychain.
- Consommation batterie mesurée et documentée sur un cas type (1 000 photos).
