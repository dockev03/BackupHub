# ADR-0013 : Clients mobiles .NET MAUI à synchronisation par réveils

- **Statut** : Proposé (spikes en ouverture des phases 12 et 13)
- **Date** : 2026-12-07

## Contexte

Les téléphones Android et iOS doivent pouvoir être sauvegardés, avec des choix locaux sur la 4G/5G et la charge, sans publication sur les stores. Les systèmes mobiles suspendent les applications, limitent l'accès aux fichiers et, sur iOS, interdisent l'exécution de binaires externes.

## Décision

- Une application **.NET MAUI** (Android + iOS), réutilisant les contrats et modèles C#.
- **Pas de flux permanent** : service `MobileGateway` unaire, appelé à chaque réveil (`CheckIn`, `ReportRun`, `GetJobSecrets`), mTLS avec clé en Keystore/Keychain.
- Préférences réseau et énergie **locales**, appliquées par les mécanismes natifs (WorkManager, BGTaskScheduler, URLSession) et seulement affichées côté serveur.
- Pas de navigation distante dans les fichiers d'un mobile.
- Moteur : **Android** : `restic` et `rclone` natifs embarqués. **iOS** : à trancher par spike entre restic en bibliothèque (fork) et `librclone` + `crypt`.
- Distribution : APK signé (Android) ; ad hoc, TestFlight ou Xcode (iOS).

## Conséquences

- Couverture des téléphones avec la même console et les mêmes alertes.
- Fiabilité de planification moindre que sur un poste, en particulier sur iOS ; affichée honnêtement dans l'UI (« dernière synchronisation »).
- Possible divergence de format de dépôt sur iOS (option B) : restauration documentée séparément.

## Alternatives écartées

- **Applications natives Kotlin et Swift** : meilleur contrôle des API système, mais deux bases de code et deux langages supplémentaires.
- **Flutter** : très bon pour l'UI, mais aucun partage de code avec le reste du projet en C#.
- **Envoi des fichiers au serveur central qui sauvegarde à la place du téléphone** : contredit le principe « les données ne transitent jamais par le serveur ».

## Validation Android

_À compléter en ouverture de la phase 12._

## Validation iOS

_À compléter en ouverture de la phase 13._
