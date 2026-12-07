# ADR-0001 : Restic + rclone comme moteur de sauvegarde

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Un outil de sauvegarde doit garantir chiffrement, déduplication, intégrité, reprise après interruption et restauration fiable. Réimplémenter ces garanties est coûteux et risqué.

## Décision

L'agent pilote les binaires **Restic** (moteur) et **rclone** (backend Google Drive via `rclone:` de Restic). BackupHub n'invente aucun format de stockage.

## Conséquences

- Un dépôt BackupHub est un dépôt Restic standard, restaurable sans BackupHub.
- L'agent embarque deux binaires externes à versions épinglées, vérifiées par SHA-256.
- L'intégration se fait par sous-processus et sortie `--json`, à tester contre les versions épinglées.
- D'autres destinations rclone (S3, SFTP, WebDAV) deviennent possibles sans changer le moteur.

## Alternatives écartées

- **Format maison** : effort et risque disproportionnés.
- **Kopia en bibliothèque/serveur** : solide, mais orchestration moins simple à encapsuler et UI propre concurrente.
- **Borg** : pas de backend Google Drive natif.
