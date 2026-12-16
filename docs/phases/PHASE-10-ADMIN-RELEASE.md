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

- [x] Un paquet de mise à jour à signature invalide est refusé par l'agent (test) (10b-1, `UpdatePackageVerifierTests` ; branché sur `UpdateAgent` en 10b-2, `UpdateManagerTests`).
- [x] Mise à jour d'un groupe d'agents réussie ; échec simulé avec retour automatique à la version précédente. (10b-2 : mise à jour d'un agent et retour arrière simulé, `UpdateManagerTests`, `UpdateGuardTests`, `AgentUpdateTests`. 10b-3 : déploiement par vagues d'un groupe, arrêt sur échec, agents hors ligne ignorés, annulation, `AgentUpdateRolloutTests` (domaine et intégration) ; écran et E2E contre un vrai agent. Le succès réel de bout en bout attend la première release signée, 10d-1.)
- [x] Export puis import sur une instance vierge : configuration identique (10a-2, `ConfigurationTransferTests`, tenant vierge ; écran et E2E en 10a-3).
- [x] Connexion par passkey fonctionnelle. (10c-1 : `PasskeyTests` avec un authentificateur logiciel, E2E avec l'authentificateur virtuel de Chromium : ajout, connexion par passkey à la place du code, suppression.)
- [ ] Un `Viewer` ne peut rien modifier (tests sur tous les endpoints mutants).
- [ ] Release taguée produisant image multi-arch, binaires, MSI, installables en suivant uniquement `DEPLOYMENT.md`.
- [ ] Une marque de démonstration construite de bout en bout avec `BRANDING-GUIDE.md`.
- [ ] Exercice de reprise : serveur supprimé, restauration d'un fichier et d'une base avec `RESTORE-MANUAL.md` seule.

## Découpage

10a-1 modèles de jobs (F40), 10a-2 export/import (F45), 10a-3 front et E2E ; 10b-1 signature des paquets, 10b-2 `UpdateAgent`, 10b-3 déploiement et front ; 10c-1 passkeys, 10c-2 utilisateurs et ré-authentification, 10c-3 durcissement ; 10d-1 release, 10d-2 documentation et `v1.0.0` (détail : `ROADMAP.md`).

## Notes 10a-1

- Décisions validées : la valeur d'un paramètre est saisie à l'application (valeur par défaut du modèle sinon), sans découverte sur l'agent ; « Bases du conteneur » est un job Compose (`{project}`) ; un job et un dépôt par agent, aucun lien gardé avec le modèle ; paquet pour Argon2id et Ed25519 reporté à 10a-2 (BouncyCastle.Cryptography 2.7.0, MIT) ; passkeys après le mot de passe, à la place du TOTP (10c-1).
- Placeholders : `{nom}` seulement pour un identifiant (lettre puis lettres et chiffres, 32 au plus) ; `*.{tmp,log}` reste un motif. Un placeholder non déclaré refuse le modèle. Une valeur n'est jamais réinterprétée (pas d'injection d'un autre paramètre) ; les chemins obtenus passent par les règles d'un job : plateforme, racines de l'agent (S4), hooks déclarés.
- API `/api/v1/job-templates` : lecture pour tout utilisateur connecté, création, modification, suppression et `POST /{id}/apply` pour les admins ; 409 `template_name_taken`, `template_builtin`, `template_limit_reached`. Les 4 modèles fournis (`docker-volumes`, `container-databases`, `windows-user-profile`, `etc-folder`) sont listés en tête, en lecture seule.
- `apply` : `agentIds` ou `groupId` (agents actifs du groupe), `destinationId`, `name?`, `enabled?`, `values?`. Tout ou rien : chaque agent est d'abord vérifié sans écriture (`IBackupJobs.CreateAsync(validateOnly)`), un refus donne 409 `template_apply_refused` avec la liste des agents en échec et la raison, aucun job créé. Réponse 201 avec les jobs et les dépôts créés **avec leur mot de passe, une seule fois** (`Cache-Control: no-store`) ; 207 si un job échoue après la vérification (changement concurrent). Audit : `JobTemplateApplied` plus un `JobCreated` par job.
- Code : `Domain/Jobs/JobTemplate`, `BuiltInJobTemplates`, `Application/Jobs/JobTemplateContracts`, `Infrastructure/Jobs/EfJobTemplates` et `JobTemplateJson`, `Server/Jobs/JobTemplateEndpoints`, migration `AddJobTemplates`. Libellés d'audit FR/EN ajoutés au front (test `auditApi.test.ts`) ; l'écran viendra en 10a-3.

## Notes 10a-2

- Décisions validées (D1 à D5) : un agent non résolu fait ignorer ses éléments (listés dans l'aperçu) au lieu de bloquer ; les dépôts sont exportés avec leur mot de passe quand le fichier porte les secrets, et sans secrets un job dont le dépôt n'existe pas sur la cible est ignoré ; les instances de bases sont exportées ; le remplacement ne touche que les types exportés et ne supprime jamais un dépôt, un modèle fourni ni le canal par défaut ; `ProtectionSettings` n'est pas exporté.
- Écarts relevés pendant le développement : une destination nouvelle sans secrets est ignorée (`secret_missing`) avec ses dépôts et jobs, l'API ne permettant pas de saisir ensuite le client OAuth ; un canal nouveau sans secrets est créé désactivé ; la phrase de passe est prise en UTF-8 telle que saisie (globalisation invariante, pas de normalisation Unicode) ; sans secrets, le chemin et l'état des dépôts restent exportés (ce ne sont pas des secrets).
- Format et sécurité : ADR-0017 et `SECURITY.md` S20. Paquet ajouté : BouncyCastle.Cryptography 2.7.0 (MIT), dans Infrastructure.
- API `/api/v1/configuration` (administrateurs, anti-CSRF, limitation de débit des routes d'authentification, `Cache-Control: no-store`) :
  - `POST /export` : `passphrase`, `includeSecrets`, `code` (TOTP, exigé avec les secrets) ; réponse `application/octet-stream` (`configuration-AAAAMMJJ-HHmm.bhcfg`).
  - `POST /import/preview` : `file` (base64), `passphrase`, `mode` (`merge` par défaut ou `replace`), `agentMap?` (agent du fichier vers agent de l'instance) ; renvoie les agents résolus, les éléments (`Add`, `Update`, `Unchanged`, `Delete`, `Skip`, `Conflict`, champs modifiés, raison), les compteurs, `canApply` et l'empreinte. Rien n'est écrit.
  - `POST /import` : mêmes champs plus `code` (TOTP, toujours exigé) et `fingerprint` (celle de l'aperçu).
  - Erreurs : 400 `invalid_file_or_passphrase`, `invalid_file`, `unsupported_version`, `invalid_code` ; 403 `locked_out` ; 409 `import_conflicts` et `import_preview_stale` (avec l'aperçu), `configuration_busy`, `keys_unreadable` ; 413 `file_too_large`.
- Code : `Application/Configuration` (`ConfigurationPayload`, `ConfigurationContracts`, `ImportPlanner`), `Infrastructure/Configuration` (`ConfigurationFileCodec`, `ConfigurationReader`, `ConfigurationApplier`, `EfConfigurationTransfer`, `PayloadShape`), `Server/Admin/ConfigurationEndpoints`, `Repository.Import`. Aucune migration. Libellés d'audit FR/EN ajoutés au front ; l'écran viendra en 10a-3.
- Tests : `ConfigurationFileCodecTests` (format, altérations, bornes, bombe de compression), `ImportPlannerTests` (correspondance, conflits, fusion et remplacement), `RepositoryImportTests`, `ConfigurationTransferTests` (aller-retour vers un tenant vierge, sans secrets, TOTP, phrase de passe, aperçu périmé, conflit sans écriture, anonyme et `Viewer`, audit et logs sans secret).

## Notes 10a-3

- Décisions validées : l'éditeur de modèle ne couvre pas les hooks, la limite d'envoi, la cohérence Docker ni les sources de bases (elles dépendent d'un agent) : ils sont conservés tels quels à la modification et à la duplication d'un modèle fourni, et rappelés dans le dialogue ; aucun paquet ajouté.
- Écrans : `/admin/templates` (liste, création, modification, duplication, suppression, application) et `/admin/configuration` (export, import en trois temps), liés depuis Paramètres > Administration ; bouton « Créer depuis un modèle » sur la page Jobs. Les modèles fournis sont traduits à partir de leur `key` (le serveur les stocke en anglais).
- Modèles : paramètres `{nom}` contrôlés côté client comme côté serveur (déclarés, noms distincts, 10 au plus). L'application choisit des agents ou un groupe et une destination connectée, demande une valeur par paramètre obligatoire, liste les agents qui refusent (409 `template_apply_refused`, rien n'est créé) et affiche une seule fois les mots de passe des dépôts créés (201, ou 207 avec les échecs).
- Configuration : phrase de passe saisie deux fois à l'export (12 à 1024 caractères), code TOTP demandé seulement avec les secrets, fichier téléchargé par `apiRequest` en mode binaire. Import : fichier, phrase de passe et mode ; aperçu (compteurs, éléments par action avec champs modifiés et raisons, correspondance des agents avec recalcul) ; puis code TOTP et empreinte de l'aperçu. Un aperçu périmé ou en conflit renvoyé par le serveur remplace l'aperçu affiché, le code est effacé après tout refus, et le remplacement exige une case de confirmation.
- Client API : `ApiError.body` garde le document d'erreur complet (liste des agents en échec, aperçu renvoyé par un import refusé) et `apiRequest` accepte `binary: true`.
- Tests : Vitest `templateDraft.test.ts`, `TemplatesPage.test.tsx`, `ConfigurationPage.test.tsx` (539 tests front verts, lint, format et build verts). Playwright : le scénario « job templates and configuration » est ajouté à la suite de `auth-flow.spec.ts` (le secret TOTP du compte n'existe que dans ce fichier) ; il couvre un modèle refusé hors des racines puis appliqué à un vrai agent, l'export chiffré avec et sans secrets, le modèle supprimé puis restauré par l'import, et l'audit. **Il n'a pas pu être exécuté ici** (pas de navigateur Playwright ni de SDK .NET dans le même environnement) : à lancer en CI ou avec `npm run e2e`.
- Vérifié à la main contre le vrai serveur (conteneur, HTTP pur, instance jetable) : liste des modèles fournis, création avec contrôle des paramètres, export, suppression, aperçu puis import (le modèle revient), audit, thèmes clair et sombre. Non vérifié à la main : application d'un modèle à un vrai agent et correspondance d'agents (couverts par les tests Vitest et le scénario E2E).

## Notes 10b-1

- Décisions validées : format minisign (signature pré-hachée `ED` seulement), commentaire de confiance signé `product=<serviceName> version=X.Y.Z rid=<rid>`, clés `updatePublicKey` et `updatePublicKeyNext` (rotation) dans `agent-brand.json`, BouncyCastle.Cryptography 2.7.0 (MIT) ajouté à l'agent pour Ed25519 et BLAKE2b. **La marque par défaut n'a pas de clé** : ses agents refusent toute mise à jour à distance jusqu'à la première release signée (10d-1), où le propriétaire générera la paire hors ligne. Précisions dans ADR-0011 et `SECURITY.md` S11.
- Vérification (`UpdatePackageVerifier.VerifyAsync`) dans l'ordre : clé embarquée, format du `.minisig` (4 lignes, 2 Kio au plus, commentaire de confiance en ASCII imprimable et tabulations), algorithme `ED`, identifiant de clé connu, signature globale du commentaire, commentaire (trois champs exactement), produit, plateforme, version strictement plus récente que la version en cours (comparée sur `X.Y.Z`, suffixe ignoré) sauf `allowDowngrade`, puis en une lecture la SHA-256 annoncée et la signature de l'empreinte BLAKE2b-512. Le paquet n'est pas lu si un contrôle précédent échoue. Codes de refus stables, sans secret (liste dans `SECURITY.md` S11).
- Construction : `build/AgentBrand.props` lit les clés (motif `^RW[A-Za-z0-9+/]{54}$`), `AgentBrand.targets` les valide (format, `updatePublicKeyNext` exige `updatePublicKey` et en diffère), le projet de l'agent les pose en `AssemblyMetadata` lues par `UpdateTrustAnchor.FromAssembly` ; une clé embarquée illisible lève une exception au lieu d'être ignorée.
- Signature : `deploy/agent/sign-package.sh <paquet> <rid> <X.Y.Z> [--brand] [--key]` appelle `minisign -S` avec le commentaire attendu et affiche la SHA-256. Procédure dans `DEPLOYMENT.md` (« Clé de signature des mises à jour d'agent »).
- Code : `src/BackupHub.Agent/Updates` (`UpdatePublicKey`, `MinisignSignature`, `UpdateManifest`, `UpdateVersion`, `UpdateTrustAnchor`, `UpdatePackageVerifier`, `UpdateVerification`). Le vérificateur n'est encore appelé par rien : `UpdateAgent` (10b-2) le branchera avec la section `updates` de `agent.json`.
- Tests : `UpdatePackageVerifierTests` (paquet valide, clé de rotation, vecteur de référence produit hors BouncyCastle par l'Ed25519 de référence de la RFC 8032 et le BLAKE2b de Python, paquet altéré, somme fausse ou malformée, commentaire altéré, autre clé, autre clé qui usurpe l'identifiant, ancien format, agent sans clé, produit, plateforme, versions, commentaires malformés, fichiers `.minisig` malformés, fins de ligne Windows, paquet non lu sur refus précoce, annulation, codes de raison) ; `AgentBrandTests` (marque par défaut sans clé, clés d'une marque de test embarquées, clés hostiles ou incohérentes refusées).
- Non vérifié ici (`minisign` absent de la machine de développement) : signature d'un paquet par le vrai `minisign` via `sign-package.sh` puis vérification par l'agent. Le vecteur de référence indépendant couvre le format ; la vérification de bout en bout avec l'outil se fera en 10b-2 ou à la première release.

## Notes 10b-2

- Décisions validées : une seule PR pour l'agent Linux, l'agent Windows et le serveur ; pas d'URL dans `UpdateAgent` mais un RPC `DownloadUpdate` (mTLS, morceaux de 1 Mio, 512 Mio au plus) ; paquet Linux = binaire single-file, paquet Windows = MSI ; retour arrière par l'ancien binaire (la garde) après `updates.rollbackAfterMinutes` (10 min, de 2 à 60) ; validation au premier `Welcome` ; réponses `ERROR_DISABLED`, `ERROR_BUSY`, `ERROR_INVALID`, `ERROR_UNSUPPORTED` ; `AgentMessage.update_event` avec `DOWNLOADING`, `REJECTED`, `INSTALLING`, `COMMITTED`, `ROLLED_BACK`, `FAILED`. Aucun paquet ajouté.
- Précision de mise en oeuvre : c'est la garde qui installe (et non l'agent avant de sortir) ; l'agent réserve le créneau unique des runs du téléchargement jusqu'à la fin du délai de retour arrière. Détail dans `PROTOCOL.md` (« Mise à jour de l'agent ») et ADR-0011.
- Agent : `src/BackupHub.Agent/Updates` (`UpdateRequest`, `UpdateJournal`, `UpdatePlatform` Linux et Windows, `UpdatePackageSource`, `UpdateEventOutbox`, `UpdateManager`, `UpdateGuard`), verbe `update-guard`, section `updates.rollbackAfterMinutes`.
- Serveur : entités `AgentUpdatePackage` et `AgentUpdate` (migration `AddAgentUpdates`, filtre de tenant), `EfAgentUpdates` (fichiers dans `<DataDirectory>/updates/<tenant>`), `DownloadUpdate` et `UpdateEvent` dans la passerelle, réussite déduite du `Hello`, expiration `timed_out` par le balayage des runs perdus, endpoints `/api/v1/agent-updates` et `POST /api/v1/agents/{id}/update` (TOTP), quatre actions d'audit (libellés FR/EN dans le front).
- Tests : agent `UpdateRequestTests`, `UpdateManagerTests`, `UpdateGuardTests`, contrats et ligne de commande ; domaine `AgentUpdateTests` ; intégration `AgentUpdateTests` (envoi, doublon, TOTP, téléchargement réservé à l'agent concerné et par morceaux, événements, `Hello`, refus, expiration, isolation des tenants).
- Non vérifié ici : cycle réel sous systemd et sous Windows (MSI) sur une machine ; la plateforme est simulée dans les tests (`FakeSystemCommands`). À faire à la première release signée (10d-1).

## Notes 10b-3

- Décisions validées : un déploiement avance par **vagues**, l'agent pilote (premier par ordre alphabétique du nom) seul d'abord, puis `waveSize` agents (5 par défaut, 1 à 50, 200 cibles au plus) ; une vague part quand la précédente est terminée ; un échec, un refus ou un retour arrière **arrête** les vagues suivantes (`haltOnFailure`, vrai par défaut) ; un agent hors ligne ou occupé (`agent_offline`, `run_in_progress`) est **ignoré** (`Skipped`) et ne compte pas comme un échec ; annulation seulement (pas de pause) ; un seul déploiement en cours par agent ; aucun paquet ajouté.
- Serveur : `AgentUpdateRollout` et `AgentUpdateRolloutTarget` (migration `AddAgentUpdateRollouts`, filtre de tenant), décision pure `AgentUpdateRollout.Decide` dans le domaine, `EfAgentUpdateRollouts`, `AgentUpdateDispatcher` (partagé avec `POST /api/v1/agents/{id}/update`), service hébergé `AgentUpdateRolloutRunner` (passe toutes les `BackupHub:Updates:RolloutInterval`, 10 s par défaut, de 1 s à 5 min, et à la création), endpoints `/api/v1/agent-updates/rollouts` (voir `PROTOCOL.md`), suppression d'un paquet refusée tant qu'un déploiement en cours le référence, trois actions d'audit.
- Sécurité : le code TOTP est redemandé une seule fois pour tout le déploiement (S11), un faux code compte pour le verrouillage (S1) et n'est jamais journalisé ; l'agent ne reçoit toujours ni URL ni commande.
- Front : `Administration > Mises à jour des agents` (`/admin/updates`, onglets Déploiements, Paquets, Historique), dialogue de déploiement (paquet, agents ou groupe, taille de vague, pilote, arrêt sur échec, code), détail par vagues, annulation avec confirmation. Rafraîchissement toutes les 4 s tant qu'un déploiement ou une mise à jour bouge.
- Tests : domaine `AgentUpdateRolloutTests` (21), intégration `AgentUpdateRolloutTests` (8), front `UpdatesPage.test.tsx` (11), E2E : paquet envoyé, déploiement vers un vrai agent qui le refuse (la marque de test n'a pas de clé de mise à jour), historique, suppression.
- Non vérifié ici : succès complet d'une mise à jour réelle (systemd, MSI) ; vérification de `sign-package.sh` avec le vrai `minisign` (10d-1).

## Notes 10c-1

- Décisions validées (ADR-0018) : passkey en second facteur seulement, à la place du code TOTP après le mot de passe ; TOTP toujours obligatoire ; ajout et suppression avec le code TOTP puis fermeture des autres sessions ; `IPasskeyHandler` d'Identity 10, sans paquet ; attestation `none`, vérification de l'utilisateur et clé résidente `preferred`, 10 passkeys par compte ; disponibles seulement en HTTPS (ou `localhost`) sur un nom d'hôte (`BackupHub:Auth:Passkeys:ServerDomain` optionnel).
- Serveur : schéma Identity version 3 (migration `AddUserPasskeys` : table `AspNetUserPasskeys`, plus les longueurs de colonnes des jetons et connexions externes du schéma v2), version fixée par `BackupHubDbContext.OnConfiguring` pour tout contexte construit hors de l'application ; `PasskeyState` (cookie d'état protégé, usage unique) ; `PasskeyEndpoints` : `POST /api/v1/auth/login/passkey/options` et `/login/passkey` (anonymes, limités en débit, étape mot de passe exigée), `GET /api/v1/auth/passkeys`, `POST /passkeys/options` (code TOTP), `POST /passkeys`, `PATCH /passkeys/{id}`, `POST /passkeys/{id}/remove` (code TOTP) ; `LoginResponse.passkey` indique à l'étape 2 qu'une passkey est utilisable ; actions d'audit `PasskeyAdded`, `PasskeyRemoved`.
- Front : `auth/webauthn.ts` (conversions base64url, sans bibliothèque), `auth/passkeysApi.ts`, bouton « Utiliser une passkey » de l'étape du second facteur, carte Passkeys des paramètres (tout rôle, son propre compte).
- Tests : intégration `PasskeyTests` (16, authentificateur logiciel `SoftAuthenticator` ES256 : ajout et connexion, signature fausse et verrouillage, usage unique, rejeu du cookie, clé d'un autre compte, autre origine, autre RP ID, code TOTP, adresse IP, suppression et sessions, renommage, isolation des tenants, limite) ; `AuthorizationPolicyTests` à jour ; Vitest `webauthn.test.ts`, `PasskeysCard.test.tsx`, parcours de connexion dans `App.test.tsx` ; E2E : carte indisponible sur 127.0.0.1, puis ajout, connexion et suppression sur `localhost` avec l'authentificateur virtuel de Chromium.
- Non vérifié ici : vraies clés (Windows Hello, Touch ID, clé USB, passkey synchronisée) derrière un vrai nom de domaine.


## Notes 10c-2

- Décisions validées : création d'un compte par **lien d'activation** (la personne choisit son mot de passe, puis enrôle sa 2FA) ; la **réinitialisation de la 2FA** retire aussi le mot de passe et produit un nouveau lien ; désactivation par une colonne `DisabledAt` (pas le verrouillage d'Identity) ; aucun administrateur n'agit sur son propre compte (`409 self`) ; ré-authentification regroupée dans un seul service, code TOTP à chaque action critique, sans fenêtre de grâce ni passkey ; code TOTP ajouté à la révocation d'un agent et à la suppression d'une destination.
- Écarts au plan : le lien est porté par le compte (`ActivationTokenHash`, `ActivationExpiresAt` sur `AspNetUsers`) plutôt que par une entité `UserInvitation` : un seul lien actif par compte, déjà isolé par le filtre du tenant, et une table de moins. Pas de garde « dernier administrateur » distincte : l'interdiction d'agir sur soi-même garantit qu'il reste toujours l'administrateur actif qui agit. La suppression d'une destination passe de `DELETE /api/v1/destinations/{id}` à `POST /api/v1/destinations/{id}/delete` (corps `{ code }`, comme `POST /passkeys/{id}/remove`). Le bouton « Révéler » du mot de passe d'un dépôt n'existe pas encore dans l'interface (seulement l'API) : rien à brancher sur le champ commun.
- Serveur : `Auth/SecondFactorVerifier` (normalisation, vérification, réponses `400 invalid_code` et `403 locked_out`, audit du refus par l'appelant) utilisé par les dépôts, la configuration, la maintenance, les restaurations de fichiers et de bases, les mises à jour, les passkeys, la révocation d'agent, la suppression de destination et les comptes ; `Infrastructure/Identity/BackupHubSignInManager` (`CanSignInAsync` refuse un compte désactivé) ; l'étape 2 de connexion (TOTP, code de récupération, passkey) revérifie `CanSignInAsync`, qu'Identity ne vérifie pas pour les codes de récupération (trou trouvé par les tests et fermé) ; `Users/UserEndpoints` (`GET /api/v1/users`, `POST /users`, `PUT /users/{id}/role`, `POST /users/{id}/disable|enable|reset-2fa|activation`, administrateurs, limités en débit) ; `Users/ActivationEndpoints` (`POST /api/v1/activation/check` et `/activation`, anonymes, limités en débit) ; `IPlatformUserDirectory.ResolveTenantByActivationTokenHashAsync` ; migration `AddUserManagement` ; option `BackupHub:Auth:ActivationLinkLifetime` (48 h, 1 h à 14 jours) ; connexion d'un compte désactivé : `403 account_disabled` seulement après le bon mot de passe ; actions d'audit `UserInvited`, `UserActivated`, `UserActivationRenewed`, `UserRoleChanged`, `UserDisabled`, `UserEnabled`, `UserTwoFactorReset`.
- Front : `components/ReauthCodeField` (remplace `maintenance/TotpField` et les champs propres aux restaurations), `lib/totpCode` (`codeOf`, `isCodeComplete`, `reauthFailureOf`) ; dialogues de révocation et de suppression de destination avec le code ; `users/` (`usersApi`, `UsersPage` : liste, invitation, rôle, désactivation, réinitialisation, lien affiché une fois) ; page publique `pages/auth/ActivationPage` (`/activate#<jeton>`, jeton retiré de l'adresse après usage) ; lien « Utilisateurs et rôles » des paramètres ; message de connexion d'un compte désactivé.
- Tests : intégration `UserManagementTests` (12 : invitation, activation et enrôlement d'un lecteur en lecture seule, liens inconnus, mal formés ou expirés, mot de passe trop court, nouveau lien, rôle et fermeture des sessions, désactivation (sessions, étape 2 TOTP et code de récupération en cours, message seulement avec le bon mot de passe), réactivation, réinitialisation de la 2FA, actions sur soi-même, codes faux et verrouillage, isolation des tenants, identifiant en double, révocation et suppression de destination avec le code) ; `PasskeyTests` : compte désactivé entre les deux étapes ; `AuthorizationPolicyTests` à jour (routes d'activation publiques) ; tests existants de révocation et de suppression de destination passés au code. Vitest `UsersPage.test.tsx`, `ActivationPage.test.tsx`, révocation et suppression de destination avec le code. E2E : scénario « users » (invitation, activation dans un autre navigateur, enrôlement, lecture seule, lien épuisé, désactivation et session perdue, audit) ; suppression de destination du scénario existant avec le code.
- Critère « Un `Viewer` ne peut rien modifier » : couvert par `AuthorizationPolicyTests.Viewer_CanRead_ButChangesNothing` sur tous les endpoints, nouveaux compris ; la revue complète reste en 10c-3.
