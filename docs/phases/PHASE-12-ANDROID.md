# Phase 12 : Application Android

Référence détaillée : `docs/MOBILE-CLIENTS.md`. Décision technique : ADR-0013.

## Objectif

Sauvegarder photos, vidéos et dossiers choisis d'un téléphone Android, en respectant les choix de l'utilisateur sur la 4G/5G et la charge.

## Périmètre

### Spike d'ouverture (à conclure avant le reste)
- Appel gRPC unaire mTLS depuis .NET MAUI Android vers le serveur (sinon repli JSON/HTTPS mTLS).
- Exécution de `restic` et `rclone` compilés pour `android/arm64`, embarqués comme bibliothèques natives et lancés depuis `nativeLibraryDir`.
- Conclusions dans ADR-0013 (section « Validation Android »).

### Application (.NET MAUI)
- Écran de configuration : URL du serveur, jeton, empreinte CA, **scan de QR code**, case « Autoriser les données mobiles (4G/5G) » (décochée par défaut), case « Uniquement en charge » (cochée par défaut), batterie minimale, sources, langue.
- Enrôlement : clé dans le Keystore Android, certificat mTLS.
- Sources : photos et vidéos via MediaStore, dossiers via le sélecteur de documents (Storage Access Framework) ; option « Tous les fichiers » (autorisée hors Play Store) pour les utilisateurs avancés.
- Planification par WorkManager avec contraintes réseau (`UNMETERED` ou `CONNECTED`) et charge ; revérification pendant le transfert, arrêt propre si le réseau devient cellulaire alors que ce n'est pas autorisé.
- Sauvegarde incrémentale restic, reprise après interruption.
- `MobileGateway` : `CheckIn`, `ReportRun`, `GetJobSecrets`.
- Écran principal d'état, bouton « Sauvegarder maintenant », notifications d'échec.
- Marque de construction (`mobile-brand.json`), APK signé, contrôle de mise à jour signé.

### Serveur et UI
- Type d'agent `Mobile`, plateforme `Android` ; carte agent mobile (dernière synchronisation, batterie, réseau, préférences en lecture seule).
- Assistant « Ajouter un agent » : QR code (URL, jeton, empreinte CA) et lien de téléchargement de l'APK servi par le serveur.
- Sources de job `MobileMedia` et `MobileFolder` ; les alertes e-mail par tâche (F36) s'appliquent, avec un délai de retard adapté (défaut 48 h).

## Critères d'acceptation

- [ ] Enrôlement par QR code en moins d'une minute.
- [ ] Wi-Fi coupé, 4G active, case 4G/5G décochée : aucune donnée envoyée (vérifié par les statistiques réseau du système).
- [ ] Case « Uniquement en charge » cochée : rien ne démarre sur batterie.
- [ ] 1 000 photos sauvegardées, puis seules les nouvelles au passage suivant ; restauration d'une photo depuis l'UI centrale vers un agent de bureau (F25).
- [ ] App tuée en plein transfert : reprise correcte au réveil suivant.
- [ ] Clé privée non extractible du Keystore (vérification de l'attribut matériel quand disponible).
