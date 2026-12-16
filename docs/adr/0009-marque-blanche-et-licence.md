# ADR-0009 : Marque blanche mono-propriétaire et licence MIT

- **Statut** : Accepté, amendé par ADR-0014 (préparation au multi-tenant)
- **Date** : 2026-12-07

## Contexte

L'outil doit pouvoir être installé n'importe où, sous la marque de celui qui l'installe. Deux modèles étaient possibles : une instance par propriétaire (A) ou une instance multi-clients (B, multi-tenant).

## Décision

- **Modèle A** : une instance = un propriétaire = une marque. Pas de multi-tenant exposé en v1 (F50 à F52 reportés) ; le modèle de données y est préparé (ADR-0014).
- Personnalisation à l'exécution (nom, logos, couleurs, textes, modèles d'e-mails) et à la construction (agent, client Windows, MSI).
- Nom par défaut : **BackupHub**, utilisé aussi pour les namespaces de code.
- Licence **MIT**. Dépendances distribuées limitées aux licences compatibles (MIT, BSD, Apache-2.0, MS-PL, MS-RL pour l'outillage WiX), contrôle automatique en CI.

## Conséquences

- Modèle de données sans notion d'organisation : plus simple, mais l'ajout du multi-tenant plus tard demandera une migration (ajout d'un `TenantId` sur les entités racines). **Amendé par ADR-0014** : `TenantId` est présent dès la v1, seule la gestion des tenants reste à exposer.
- Pour garder cette porte ouverte : pas d'état global implicite, accès aux données centralisé via les repositories de la couche Infrastructure.
- MIT permet à un tiers d'en faire un produit fermé ; choix assumé.
- Restic (BSD-2) et rclone (MIT) sont redistribuables avec les binaires.

## Alternatives écartées

- **Multi-tenant dès la v1** : coût élevé, non nécessaire au besoin actuel.
- **AGPL** : protège contre un SaaS fermé, mais freine l'adoption en marque blanche.
