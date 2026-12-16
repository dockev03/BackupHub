# ADR-0005 : Gestion des secrets et exécution hors ligne

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Les sauvegardes doivent continuer si le serveur central est indisponible. Or elles nécessitent le token Google Drive et le mot de passe Restic.

## Décision

- Côté serveur : secrets chiffrés au repos via ASP.NET Core Data Protection (trousseau sur volume dédié, protégé par certificat). Précision du 2026-12-16 : le certificat (PKCS#12, clé RSA) et son mot de passe sont fournis par secret Docker hors du volume et sont **obligatoires** ; le trousseau en clair n'est possible qu'avec `AllowUnprotectedKeys`, réservé au développement. Les clés en clair d'une installation antérieure sont chiffrées sur place au démarrage (`SECURITY.md` S5).
- Transmission à l'agent uniquement via `GetJobSecrets` (mTLS), injection par variables d'environnement du sous-processus.
- **Cache local chiffré** des secrets des jobs de l'agent, pour l'exécution hors ligne : DPAPI machine sous Windows ; fichier `0600` root chiffré par une clé locale sous Linux.

## Conséquences

- Les sauvegardes programmées ne dépendent pas de la disponibilité du serveur.
- **Risque accepté** : un attaquant root sur une machine peut lire les secrets de cette machine. Il pourrait de toute façon lire les données source ; l'impact supplémentaire est l'accès au dépôt Drive de cette machine.
- Atténuation : un dépôt par agent, révocation possible depuis l'UI, rotation du token Drive documentée.

## Alternatives écartées

- **Aucun cache** : sauvegardes bloquées dès que le serveur tombe, inacceptable pour un outil de sauvegarde.
- **Secrets définis uniquement sur chaque agent** : perte de la centralisation demandée.
