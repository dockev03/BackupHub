# Phase 10 : Administration avancée, mises à jour signées, durcissement et release

Fonctionnalités : F40, F41, F45, plus les éléments transverses de fin de v1.

## Objectif

Rendre la plateforme distribuable en marque blanche : administrable, à jour, durcie, documentée, publiée.

## Périmètre

### Modèles de jobs (F40)
- `JobTemplate` : sources paramétrées (ex. `{dockerVolumesRoot}`), exclusions, planning, rétention, notifications.
- Modèles fournis : « Volumes Docker », « Bases du conteneur », « Profil utilisateur Windows », « Dossier /etc ».
- Création de job depuis un modèle, application à un groupe d'agents.

### Mise à jour des agents (F41)
- Pipeline de release produisant des paquets signés (clé hors ligne, signature Ed25519/minisign), clé publique embarquée dans l'agent à la construction.
- `UpdateAgent` : téléchargement, vérification de signature et de somme, remplacement, redémarrage du service, retour à la version précédente si pas de reconnexion sous N minutes.
- Déploiement par agent ou par groupe, progressif, avec état ; 2FA et audit.
- Windows : mise à jour via le MSI signé.

### Export/import de configuration (F45)
- Export chiffré par phrase de passe (Argon2id + AES-GCM) : marque, destinations, jobs, modèles, notifications, groupes, avec ou sans secrets.
- Import avec aperçu des différences et choix fusion/remplacement.
- N'inclut ni la CA ni les comptes utilisateurs (documenté).

### Authentification et utilisateurs
- Passkeys/WebAuthn en second facteur.
- Gestion des utilisateurs (Admin) : rôles `Admin`/`Viewer`, désactivation, réinitialisation 2FA (auditée).
- Ré-authentification 2FA pour les actions critiques (révéler un mot de passe de dépôt, révoquer, supprimer, mettre à jour un agent, importer une configuration).

### Durcissement
- Revue complète avec la checklist de `SECURITY.md` et `/security-review`.
- Tests d'autorisation pour **tous** les endpoints (anonyme, Viewer, Admin).
- Scan Trivy des images sans vulnérabilité critique corrigeable ; dépendances à jour.

### Release et documentation
- Images serveur multi-arch publiées (GHCR), binaires agent signés, MSI, sommes SHA-256, notes de version.
- Workflow de release paramétrable par marque (`branding/<marque>`).
- `docs/OPERATIONS.md` : mise à jour serveur et agents, sauvegarde du serveur, rotation de la CA et de la clé de signature, perte du serveur, perte d'un agent.
- `docs/RESTORE-MANUAL.md` : restauration complète sans BackupHub, testée.
- `docs/BRANDING-GUIDE.md` : produire sa propre marque de bout en bout.

## Critères d'acceptation

- [ ] Un paquet de mise à jour à signature invalide est refusé par l'agent (test).
- [ ] Mise à jour d'un groupe d'agents réussie ; échec simulé avec retour automatique à la version précédente.
- [ ] Export puis import sur une instance vierge : configuration identique.
- [ ] Connexion par passkey fonctionnelle.
- [ ] Un `Viewer` ne peut rien modifier (tests sur tous les endpoints mutants).
- [ ] Release taguée produisant image multi-arch, binaires, MSI, installables en suivant uniquement `DEPLOYMENT.md`.
- [ ] Une marque de démonstration construite de bout en bout avec `BRANDING-GUIDE.md`.
- [ ] Exercice de reprise : serveur supprimé, restauration d'un fichier et d'une base avec `RESTORE-MANUAL.md` seule.
