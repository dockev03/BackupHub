# Phase 07 : Restauration, snapshots, intégrité et protection

Fonctionnalités : F20, F21, F24, F25, F26, F23.

## Objectif

Restaurer finement depuis l'UI, vérifier régulièrement que les sauvegardes sont saines et restaurables, et se protéger contre les suppressions intempestives.

## Périmètre

### Snapshots et restauration de fichiers (F21, F24, F25)
- `ListSnapshots`, `ListSnapshotDirectory` (un niveau, pagination, mêmes principes que le navigateur de fichiers).
- `DiffSnapshots` (`restic diff --json`) : ajouts, modifications, suppressions, avec volumes.
- `RestoreFiles` : snapshot entier ou sélection, vers `restoreDirectory` de l'agent dans un sous-dossier horodaté. Jamais d'écrasement en place.
- Restauration vers **un autre agent** (F25) : l'agent cible reçoit les secrets du dépôt source pour la durée de l'opération uniquement ; audit renforcé ; réservé aux Admins avec ré-authentification 2FA.

### Intégrité (F20)
- `CheckRepository` planifiable par dépôt : `restic check` + `--read-data-subset` (défaut : 5 %, mensuel complet optionnel).
- Résultats dans `IntegrityCheck`, affichés dans l'UI et remontés au tableau de bord.

### Test de restauration automatique (F23)
- `VerifyRestore` planifiable par job : choisit aléatoirement N fichiers (et pour les bases, restaure le dump dans une base temporaire si possible), restaure dans un dossier temporaire, vérifie les sommes avec la source quand elle n'a pas changé (ou `restic restore --verify`), nettoie.
- Rapport consultable et téléchargeable.

### Protection contre la suppression (F26)
- Seuil minimal de conservation (défaut 7 jours) appliqué à toute rétention et à toute suppression.
- Suppression manuelle de snapshots : `DeletionRequest` différée (défaut 24 h), annulable, 2FA, audit.
- Avertissement visible dans l'UI : Google Drive n'est pas immuable (voir `SECURITY.md` S15).

## Critères d'acceptation

- [ ] Restauration d'un fichier unitaire et d'un dossier sur Linux et Windows, contenu identique (sommes).
- [ ] Restauration hors `restoreDirectory` impossible (tests).
- [ ] Restauration vers un autre agent fonctionnelle ; les secrets du dépôt source ne restent pas dans le cache de l'agent cible (test).
- [ ] Comparaison de deux snapshots cohérente avec `restic diff` en ligne de commande.
- [ ] Un dépôt volontairement corrompu est détecté par `CheckRepository`.
- [ ] Un test de restauration automatique produit un rapport et ne laisse aucun fichier temporaire.
- [ ] Une rétention qui supprimerait un snapshot de moins de 7 jours est refusée ; une demande de suppression est annulable pendant son délai de grâce.
