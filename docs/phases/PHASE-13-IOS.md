# Phase 13 : Application iOS

Référence détaillée : `docs/MOBILE-CLIENTS.md`. Décision technique : ADR-0013.

## Objectif

Proposer sur iPhone la sauvegarde des photos, vidéos et fichiers choisis, dans les limites imposées par iOS, avec les mêmes réglages que sur Android.

## Contraintes à accepter

- iOS interdit de lancer des binaires externes : `restic` et `rclone` ne peuvent pas être exécutés comme sur les autres plateformes.
- Les tâches de fond s'exécutent quand le système le décide (souvent la nuit, en charge) ; aucune heure n'est garantie.
- Accès limité aux photos (PhotoKit) et aux fichiers explicitement choisis par l'utilisateur.
- Distribution hors App Store : Xcode avec compte gratuit (7 jours), ou compte Apple Developer payant (ad hoc, TestFlight).

## Périmètre

### Spike d'ouverture (à conclure avant le reste)
Évaluer et choisir le moteur iOS, résultat dans ADR-0013 (section « Validation iOS ») :
- **Option A** : restic compilé en bibliothèque (gomobile ou `c-archive`) via une fine couche d'API sur un fork, appelée depuis .NET. Avantage : même format de dépôt que partout. Risque : maintenance du fork.
- **Option B** : `librclone` (bibliothèque officielle de rclone pour l'intégration) avec le backend `crypt`, en mode copie uniquement. Avantage : intégration prévue par rclone. Limite : format différent (fichiers chiffrés par rclone, pas de déduplication restic), restauration par rclone + mot de passe crypt.
- Critères : taille de l'app, mémoire en tâche de fond (limites strictes d'iOS), reprise après suspension, restauration depuis l'UI centrale.

### Application
- Même application .NET MAUI que la phase 12 : configuration (URL, jeton, empreinte CA, QR code, 4G/5G, uniquement en charge, batterie minimale), écran d'état.
- Clé et secrets dans la Keychain (`ThisDeviceOnly`).
- `BGProcessingTask` avec `requiresExternalPower` selon la case, `requiresNetworkConnectivity` ; transferts sans accès cellulaire si non autorisé (`allowsCellularAccess`, `allowsExpensiveNetworkAccess`).
- Sauvegarde au premier plan quand l'utilisateur ouvre l'app (bouton « Sauvegarder maintenant »), qui reste le mode le plus fiable sur iOS.
- Sources : photothèque (PhotoKit, y compris ajouts depuis la dernière sauvegarde), dossiers choisis dans Fichiers (signets de sécurité).
- Documentation de distribution (ad hoc, TestFlight, compte gratuit) pour la marque.

## Critères d'acceptation

- [ ] Spike conclu et ADR-0013 mis à jour avant le développement de l'application.
- [ ] Case 4G/5G décochée : aucune donnée envoyée en cellulaire (test sur appareil).
- [ ] Sauvegarde de la photothèque au premier plan, puis incrémentale en tâche de fond une nuit en charge.
- [ ] Restauration d'une photo depuis l'UI centrale.
- [ ] Application installable sur un appareil de test par la méthode documentée.
