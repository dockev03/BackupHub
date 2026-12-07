# Phase 01 : Authentification et squelette de l'interface

## Objectif

Un serveur qui démarre avec sa base, une UI stylée accessible uniquement après **mot de passe + TOTP**, et la coquille de navigation de l'application.

## Périmètre

### Serveur
- `BackupHub.Server` héberge l'API `/api/v1` et le front buildé (fichiers statiques, fallback SPA).
- EF Core + PostgreSQL, migrations, `DbContext` dans Infrastructure.
- ASP.NET Core Identity avec cookie (pas de JWT pour le navigateur).
- **2FA obligatoire** : politique d'autorisation globale exigeant un utilisateur authentifié **et** `TwoFactorEnabled`. Exception unique : endpoints d'enrôlement TOTP.
- Endpoints : `POST /api/v1/auth/login`, `POST /api/v1/auth/login/2fa`, `POST /api/v1/auth/login/recovery`, `POST /api/v1/auth/logout`, `GET /api/v1/auth/me`, `POST /api/v1/auth/2fa/setup` (renvoie l'URI `otpauth://` et la clé), `POST /api/v1/auth/2fa/verify`, `POST /api/v1/auth/2fa/recovery-codes`.
- **Initialisation** : au premier démarrage sans utilisateur, génération d'un jeton de setup affiché une fois dans les logs ; les endpoints `/api/v1/setup/*` ne sont disponibles que tant qu'aucun utilisateur n'existe.
- **Marque** (W01) : `IBrandProvider` (surcharges en base > dossier monté > défaut embarqué), endpoint public `GET /api/v1/branding`, service des assets avec les protections de `SECURITY.md` S13, API d'administration de la marque.
- Préfixe d'API versionné `/api/v1` dès cette phase (prépare F42).
- Lockout Identity, rate limiting (`Microsoft.AspNetCore.RateLimiting`) sur `/api/v1/auth/*` et `/api/v1/setup`.
- Anti-forgery sur les requêtes mutantes ; en-têtes de sécurité (voir `SECURITY.md` S2).
- Audit : modèle `AuditEntry` + service, événements de connexion et de 2FA.
- **Accès direct** (NET1, ADR-0012) : Kestrel écoute en HTTPS (défaut 8443) avec certificat auto-signé généré au premier démarrage (SAN : IP et noms configurés, empreinte dans les logs) ou certificat fourni ; port HTTP (défaut 8080) en redirection, désactivable ; mode HTTP pur sur option explicite, avec bandeau d'avertissement et cookie sans `Secure` dans ce seul cas. `ForwardedHeaders` limités à `TrustedProxies`.
- Health checks `/health/live` et `/health/ready`.
- **Préparation multi-tenant** (ADR-0014, `SECURITY.md` S19) : entité `Tenant` et tenant par défaut créé au premier démarrage ; `TenantId` sur les utilisateurs et l'audit ; `ITenantContext` (claim de tenant posée à la connexion, fermeture par défaut) ; filtres de requête globaux et intercepteur d'enregistrement ; sous-clé Data Protection par tenant. Aucune interface de gestion des tenants.
- Rôles `Admin` et `Viewer` (S1) définis dès cette phase, avec leurs politiques ; `Viewer` n'est utilisé que par les tests (pas d'écran de gestion des utilisateurs).
- Dockerfile serveur multi-stage (build front + build .NET), utilisateur non root ; `deploy/docker-compose.yml` avec PostgreSQL.
- Workflow `release.yml` : le push d'un tag `vX.Y.Z` publie l'image serveur sur GHCR.

### Front
- Thème (clair par défaut en suivant le système au premier lancement, sombre complet), design tokens Tailwind, polices (voir `UI.md`).
- **Assistant de premier démarrage** (W06) : étapes langue, admin, TOTP, URL publiques, marque ; l'étape « première destination » est ajoutée en phase 04.
- Écran Administration > Marque avec aperçu en direct (W01, W02).
- Pages : connexion, saisie TOTP, utilisation d'un code de récupération, enrôlement TOTP obligatoire (QR code généré côté client depuis l'URI), affichage unique des codes de récupération.
- Layout applicatif : barre supérieure avec navigation en pilule (pas de barre latérale, voir `UI.md`), pages vides « Tableau de bord », « Agents », « Jobs », « Exécutions », « Destinations », « Audit », « Paramètres ».
- Page Audit fonctionnelle (liste paginée, filtres simples).
- Gestion de session expirée (redirection propre vers la connexion).

## Découpage en sous-étapes

La phase compte plus de 6 fonctionnalités : elle est livrée en cinq sous-étapes regroupées par code touché. Les sous-étapes sont publiées en préversion ; `v0.1.0` marque la phase complète.

| Sous-étape | Code touché | Contenu | Version |
|---|---|---|---|
| 1a Socle serveur et déploiement | Server, Infrastructure, deploy, CI | Hébergement `/api/v1` et front (repli SPA), health checks, options typées ; EF Core + PostgreSQL et migrations au démarrage ; NET1 (HTTPS 8443, HTTP 8080, mode HTTP pur) ; `TrustedProxies` ; en-têtes de sécurité ; Dockerfile, docker-compose, `release.yml` | `v0.1.0-alpha.1` |
| 1b Authentification et audit (serveur) | Domain, Application, Infrastructure, Server | Identity et cookie, rôles ; TOTP et politique 2FA globale ; jeton et endpoints de setup ; lockout et rate limiting ; anti-forgery ; audit (`AuditEntry`, API paginée, entrée de démarrage en HTTP pur) | `v0.1.0-alpha.2` |
| 1c Marque (W01) | Infrastructure, Server, web | `IBrandProvider` et `GET /api/v1/branding` ; assets `/branding/*` ; API d'administration ; marque chargée depuis l'API, titre et favicon dynamiques ; écran Administration > Marque | `v0.1.0-alpha.3` |
| 1d Écrans d'authentification et coquille | web, E2E | Client API et session expirée ; connexion, TOTP, récupération ; enrôlement TOTP et codes ; assistant de premier démarrage (W06) ; layout et bandeau HTTP pur ; page Audit | `v0.1.0-alpha.4` |
| 1e Préparation multi-tenant | Domain, Application, Infrastructure, Server | Entité `Tenant` et tenant par défaut ; `TenantId` sur `ApplicationUser` et `AuditEntry` (migration, lignes existantes rattachées au tenant par défaut) ; `ITenantContext` et claim de tenant ; filtres globaux, intercepteur d'enregistrement, purpose Data Protection par tenant ; tests d'isolation | `v0.1.0` |

## Hors périmètre

Passkeys/WebAuthn (prévu phase 10), gestion multi-utilisateurs (seul l'admin initial en v1 de cette phase), gestion des tenants (création, inscription, marque par tenant : après la v1, ADR-0014).

## Critères d'acceptation

- [x] `docker compose up` démarre serveur + base ; migrations appliquées automatiquement. _(1a : `DatabaseTests`, smoke test CI `deploy/smoke-test.sh`.)_
- [x] UI joignable sur `https://<IP>:8443` sans reverse proxy ; `http://<IP>:8080` redirige ; certificat auto-signé conservé entre redémarrages. _(1a : `KestrelTests`, smoke test CI.)_
- [x] Mode HTTP pur : connexion et TOTP fonctionnels, bandeau visible ; mode HTTPS : cookie `Secure` présent (tests). _(1b : serveur couvert par `LoginTests.PlainHttpMode_SignInWorks_AndCookiesAreNotSecure` et `SessionCookie_IsSecureHttpOnlyStrict_OverHttps`. 1d-2 : `ServerInfoTests.Me_ReportsInsecureHttp_OnlyInPlainHttpMode` (serveur) et `Enrollment.test.tsx` « plain HTTP banner » (bandeau présent en HTTP pur, absent en HTTPS).)_
- [x] Derrière un reverse proxy de test, l'IP client réelle est journalisée uniquement si le proxy est déclaré de confiance. _(1b : `AuditTests.SourceIp_IsTheForwardedOne_OnlyBehindATrustedProxy`, Kestrel réel.)_
- [x] Le jeton de setup permet de dérouler l'assistant une seule fois ; `/api/v1/setup/*` renvoie 404 ensuite. _(1b : API couverte par `SetupAndEnrollmentTests`. 1d-2 : `Setup.test.tsx` « runs every step once » (assistant complet), « answers with the sign-in page once setup is over », « sends the sign-in page to the wizard » ; le parcours contre un vrai serveur est en E2E (1d-3).)_
- [x] Une marque personnalisée (nom, logo, accent) s'applique à la page de connexion, au titre et au favicon sans redémarrage. _(1c : titre, favicon et tokens suivent l'enregistrement sans rechargement, couvert par `BrandProvider.test.tsx`, `BrandAdminPage.test.tsx` et vérifié dans Chromium. 1d-1 : page de connexion, `App.test.tsx` « applies the custom name, logo and accent served by the API ».)_
- [x] Un SVG contenant un script téléversé comme logo n'exécute rien (test). _(1c : `BrandingTests.AnUploadedSvgWithAScript_IsServedWithTheSandboxPolicy` (serveur) ; vérifié dans Chromium : « Blocked script execution », aucune boîte de dialogue.)_
- [x] Un utilisateur authentifié par mot de passe sans TOTP ne peut appeler **aucun** endpoint hors enrôlement 2FA (test d'intégration parcourant tous les endpoints). _(1b : `AuthorizationPolicyTests`.)_
- [x] Code TOTP invalide refusé, code valide accepté, fenêtre de tolérance par défaut d'Identity. _(1b : `LoginTests`.)_
- [x] Code de récupération utilisable une seule fois. _(1b : `LoginTests.RecoveryCode_WorksOnlyOnce`, codes stockés hachés.)_
- [x] Lockout déclenché après le nombre d'échecs configuré. _(1b : `LoginTests.Lockout_*`, mot de passe, TOTP et codes de récupération.)_
- [x] Requête mutante sans jeton anti-forgery refusée. _(1b : `AntiforgeryAndRateLimitingTests`.)_
- [x] En-têtes de sécurité présents (test d'intégration). _(1a : `SecurityHeadersTests`.)_
- [x] Événements de connexion visibles dans la page Audit. _(1b : événements et `GET /api/v1/audit` couverts par `AuditTests`. 1d-3 : `AuditPage.test.tsx` (libellés, filtres, pagination) et E2E `audit page: sign-in, setup and brand events...` contre un vrai serveur.)_
- [x] Rendu soigné en sombre et clair, utilisable sur mobile pour la connexion. _(1d-3 : E2E `sign-in page is usable on a phone (light|dark)` (375 px, sans défilement horizontal, captures dans `test-results/`) ; vérifié visuellement dans Chromium en clair et en sombre, sur mobile et bureau.)_
- [x] Un tenant par défaut existe dès le premier démarrage ; l'admin créé par le setup et toutes les entrées d'audit existantes y sont rattachés après migration (test). _(1e : `TenantIsolationTests.DefaultTenant_ExistsFromTheFirstStart`, `SetupAdministrator_AndTheirAuditEntries_BelongToTheDefaultTenant`, `Migration_AttachesExistingUsersAndAuditToTheDefaultTenant_WithoutBypassingTheAppendOnlyTrigger`.)_
- [x] Avec deux tenants créés en test, un utilisateur d'un tenant ne voit ni n'écrit aucune donnée de l'autre (utilisateurs, audit), y compris via `GET /api/v1/audit` (test d'isolation). _(1e : `Users_AreIsolatedBetweenTenants`, `Audit_IsIsolatedBetweenTenants_ExceptPlatformEventsShownToTheDefaultTenant`, `AuditEndpoint_ListsOnlyTheTenantOfTheSession`, `SignIn_ThenSession_CarryTheTenantOfTheAccount`, `SessionWithoutTenantClaim_IsRefused`.)_
- [x] Un accès aux données sans tenant résolu lève une exception (test) ; une entité enregistrée avec le `TenantId` d'un autre tenant est refusée (test). _(1e : `AccessWithoutATenant_Throws`, `EntityOfAnotherTenant_IsRefused`, `TenantId_CannotBeChanged`, `NewEntity_TakesTheTenantOfTheContext`, `TenantOfAScope_CannotChange`.)_
- [x] Un secret chiffré pour un tenant ne se déchiffre pas dans le contexte d'un autre (test). _(1e : `Secret_ProtectedForOneTenant_CannotBeReadByAnother`, `Secret_WithoutATenant_CannotBeProtected`.)_

## Notes de réalisation

### 1a Socle serveur et déploiement

- **Configuration** : sections `BackupHub` (`PublicUrl`, `DataDirectory`, `TrustedProxies`) et `BackupHub:Ui` (`HttpsPort`, `HttpPort`, `AllowInsecureHttp`, `Tls:CertificatePath`, `Tls:KeyPath`, `Tls:SubjectAltNames`), validées au démarrage. Les listes sont des chaînes séparées par des virgules (plus simples en variables d'environnement).
- **Certificat auto-signé** : ECDSA P-256, 825 jours, régénéré 30 jours avant expiration ou si les noms configurés changent ; sujet `CN=<premier nom>` (aucun nom de produit). Clé en `0600`, dossier en `0700`.
- **Redirection HTTP** : 307 vers le port HTTPS de `PublicUrl` s'il est en HTTPS (Docker peut remapper les ports), sinon vers `HttpsPort`.
- **CSP** : `style-src 'self'` sans `unsafe-inline` suffit (React et framer-motion passent par le CSSOM). Vite n'intègre plus les polices en `data:` pour respecter `font-src 'self'`. Vérifié dans Chromium sur l'image Docker : aucune violation.
- **Image** : IL portable publié une seule fois, image finale `aspnet:10.0-noble-chiseled` sans shell ; healthcheck par `--health-probe` (certificat épinglé). Build arm64 vérifié sans émulation.
- **Tests** : Testcontainers PostgreSQL 18 ; les tests qui en dépendent portent le trait `Category=RequiresDocker` et sont exclus du job Windows (pas de conteneurs Linux sur ses runners).
- **Écarts assumés** : volumes Docker nommés au lieu de dossiers `./data/*` (décision C7) ; `postgres:18` monté sur `/var/lib/postgresql` (C8) ; le critère « IP réelle derrière un proxy de confiance » sera vérifié de bout en bout en 1b avec l'audit (1a teste la configuration de `ForwardedHeaders`).

### 1b Authentification et audit (serveur)

- **Paquet ajouté** : `Microsoft.AspNetCore.Identity.EntityFrameworkCore` (MIT). Rate limiting, anti-forgery et Data Protection viennent du framework partagé.
- **Politique 2FA** : la politique par défaut et la politique de repli exigent un utilisateur authentifié **et** la claim `amr=mfa`, posée par Identity quand le second facteur est vérifié dans la session. Les politiques nommées (`Reader`, `Admin`) partent de la même exigence. Une session ouverte par mot de passe seul n'atteint que `me`, `2fa/setup` et `2fa/verify` (politique `TwoFactorEnrollment`). `AuthorizationPolicyTests` parcourt tous les endpoints `/api/v1` : un nouvel endpoint est couvert sans rien ajouter, et tout `AllowAnonymous` doit être déclaré dans la liste publique du test.
- **Sessions** : cookie `HttpOnly`, `SameSite=Strict`, `Secure` et préfixe `__Host-` sauf en mode HTTP pur ; noms neutres (`session`, `session-2fa`, `af`). Le security stamp est vérifié à **chaque** requête : la déconnexion change le stamp et ferme toutes les sessions du compte (choix assumé : pas de stockage de sessions côté serveur). `OnRefreshingPrincipal` conserve la claim `amr=mfa`, qu'Identity perdrait à la revalidation.
- **Écarts d'Identity corrigés** : (1) les codes de récupération sont stockés en clair par défaut ; `HashedRecoveryCodesUserStore` ne garde que leur SHA-256 (codes aléatoires à forte entropie). (2) `TwoFactorRecoveryCodeSignInAsync` ne vérifie pas le verrouillage et ne compte pas les échecs ; l'endpoint le fait. Le verrouillage reste à durée fixe (Identity), pas progressif.
- **Anti-forgery** (modèle SPA) : `GET /api/v1/auth/antiforgery` dépose le cookie lisible `XSRF-TOKEN`, renvoyé dans l'en-tête `X-XSRF-TOKEN`. Toutes les requêtes mutantes de `/api` sont vérifiées, connexion comprise. Le jeton est lié à l'identité : les endpoints qui changent l'identité (connexion, vérification TOTP, déconnexion, création de l'admin) en réémettent un ; le front doit le relire après chaque réponse.
- **Rate limiting** : fenêtre fixe par IP (après résolution des proxys de confiance) sur les étapes de connexion, `2fa/*` et `/setup/*` ; `me` et `antiforgery` en sont exclus (appelés à chaque chargement, sans intérêt pour la force brute).
- **Setup** : jeton de 32 octets aléatoires, gardé en mémoire sous forme de hachage, comparé en temps constant, logué une fois par démarrage tant qu'aucun compte n'existe. `GET /status`, `POST /token`, `POST /admin` ; la création de l'admin est sérialisée (pas de double admin), ferme le setup et ouvre une session limitée à l'enrôlement TOTP. Les étapes « URL publiques » et « marque » de l'assistant passeront par des endpoints authentifiés (1c, 1d).
- **Issuer TOTP** : nom d'hôte de la requête en attendant la marque (1c), qui fournira le nom du produit.
- **Audit** : table `AuditEntries` sans clé étrangère vers l'utilisateur (l'entrée survit au compte), `Details` en `jsonb`, identifiants UUID v7. Un trigger PostgreSQL refuse `UPDATE`, `DELETE` et `TRUNCATE`. Chaque écriture passe par son propre contexte EF. `GET /api/v1/audit` (politique `Reader`) : `page`, `pageSize` (max 200), `action`, `success`, `from`, `to`.
- **Correctif de la 1a (S2)** : avec `TrustedProxies` vide, `ForwardedHeadersMiddleware` acceptait `X-Forwarded-For` de **n'importe quelle source** (comportement d'ASP.NET quand les deux listes sont vides). Les en-têtes transférés sont désormais désactivés quand aucun proxy n'est déclaré ; vérifié de bout en bout avec Kestrel.
- **Reporté** : chiffrement de la clé TOTP en base et des clés Data Protection au repos (avertissement « No XML encryptor configured » dans les logs), en phase 10 avec le durcissement ; protection contre le rejeu d'un même code TOTP dans sa fenêtre de validité (non gérée par Identity).

### 1c Marque (W01)

- **Couches** : surcharges en base (table `BrandSettings`, une ligne) > dossier monté (`BackupHub:Branding:Directory`, défaut `branding` relatif à la racine du contenu, soit `/app/branding` dans l'image) > défaut embarqué (`branding/default` en `EmbeddedResource`, source unique partagée avec le front). La résolution est champ par champ ; une valeur invalide d'un `brand.json` monté est ignorée, jamais une erreur. Le cache est invalidé à chaque modification et expire après 30 s, donc le dossier monté se relit sans redémarrage.
- **Surcharges minimales** : le serveur ne stocke que les valeurs qui diffèrent de ce que donnent le dossier et le défaut. Remettre une valeur identique à l'héritée la « réhérite », et un changement ultérieur du dossier s'applique.
- **Images** : les logos téléversés sont en base (`BrandAssets`, `bytea`, 512 Kio par défaut, `BackupHub:Branding:MaxAssetBytes`). Le type est détecté **par le contenu** (signatures PNG, WebP, ICO ; SVG = XML bien formé sans DTD, racine `svg`), jamais par l'extension ni l'en-tête. Le nom servi est généré (`custom-<slot>.<ext>`). `/branding/{nom}` ne sert que les images référencées par la marque active (liste blanche), avec `nosniff`, `ETag`, `no-cache`, et `Content-Security-Policy: sandbox` pour tout SVG (S13). Le dossier monté n'est jamais navigable.
- **Téléversement** : corps brut de la requête (`PUT /api/v1/admin/branding/assets/{slot}`), pas de multipart : plus simple, sans liaison de formulaire. Taille contrôlée sur `Content-Length` **et** pendant la lecture (un envoi fragmenté ne passe pas).
- **API d'administration** (politique `Admin`, anti-forgery global) : `GET`/`PUT /api/v1/admin/branding`, `PUT`/`DELETE …/assets/{slot}`, `POST …/reset`. Audit : `BrandUpdated` (noms des champs, jamais les valeurs), `BrandAssetUploaded`, `BrandAssetRejected`, `BrandAssetRemoved`, `BrandReset`.
- **Émetteur TOTP** : nom du produit de la marque (sans `:`), comme prévu en 1b.
- **ADR-0014** : `BrandSettings` et `BrandAsset` restent globaux (pas de `TenantId`), commentaire sur l'entité.
- **Front** : `GET /api/v1/branding` remplace `brand.json` statique ; `version` ajoutée aux URL d'images pour rafraîchir logos et favicon. Client API minimal (`src/api/client.ts`, jeton anti-forgery relu à chaque requête) que la 1d étendra (session expirée). L'écran est monté provisoirement sur `/admin/brand` par un test du chemin dans `App.tsx` : la 1d le rattache au layout et au routeur. L'aperçu pose les tokens résolus sur son propre conteneur (les tokens dérivés de `:root` ne suivent pas un `--brand-*` local) et n'affecte l'application qu'après enregistrement.
- **Dev** : sans serveur, `npm run dev` répond `/api/v1/branding` et `/branding/*` depuis `branding/default` (ou `BRAND_DIR`) ; avec `DEV_API_URL`, `/api` et `/branding` sont relayés au vrai serveur. Le build du front n'embarque plus `dist/branding` (le serveur embarque le défaut).
- **Tests** : la fixture PostgreSQL passe à `max_connections=1000` (une pool Npgsql par serveur de test saturait la limite de 100).
- **Reporté** : la marque appliquée à la page de connexion et l'étape « marque » de l'assistant (1d, qui réutilisera l'API authentifiée).

### 1d-1 Socle et connexion

- **Découpage de la 1d** (validé) : 1d-1 client, routeur, garde, connexion/TOTP/récupération, layout ; 1d-2 enrôlement TOTP, assistant W06, bandeau HTTP pur ; 1d-3 page Audit et E2E Playwright.
- **Paquet ajouté** : `react-router` (MIT), mode bibliothèque, routeur à historique du navigateur (le serveur repli SPA déjà en place).
- **Garde** : toute route hors `/login*` et `/enroll` est sous `RequireAuth`, qui exige `GET /auth/me` avec `secondFactorVerified` ; une session par mot de passe seul est envoyée sur `/enroll` (écran réel en 1d-2, simple page d'attente avec déconnexion en 1d-1). Le serveur reste la source de vérité : le front ne fait que lire `me`.
- **Session expirée** : `client.ts` appelle un gestionnaire sur tout 401 d'un appel authentifié (pas pour `auth/login*`, `auth/me`, `auth/logout`, `auth/antiforgery`, `setup/*`, où 401 est une réponse normale). L'identité en cache est vidée, la garde redirige vers `/login?expired=1&returnTo=<page>`. `returnTo` n'accepte qu'un chemin interne (`returnTo.ts`, tests des formes `//hôte`, `\`, schémas, caractères de contrôle).
- **Brouillons** : `useDraft` garde un formulaire en `sessionStorage` pour qu'il survive à l'expiration (utilisé par Administration > Marque) ; réservé aux champs non secrets, purgé à la déconnexion.
- **Marque rattachée au layout** : Paramètres > Administration > Marque (`/admin/brand`). Le lien n'est montré qu'au rôle `Admin` (confort d'interface, le serveur applique la politique `Admin`). L'ancien test du chemin de `App.tsx` est supprimé ; la démo du design system reste sur `/design` en développement seulement, derrière la garde.
- **Layout** : barre supérieure et navigation en pilule, sans barre latérale ; sur téléphone la navigation passe sur sa propre ligne, défilable. Pages vides Tableau de bord, Agents, Jobs, Exécutions, Destinations, Audit, Paramètres.
- **Reste pour 1d-2 et 1d-3** : enrôlement TOTP (QR côté client, codes une seule fois), assistant, bandeau HTTP pur (demande de champ serveur en attente de décision), URL publiques en lecture seule (champ serveur à ajouter), page Audit, parcours E2E ; les critères « mode HTTP pur », « jeton de setup », « événements dans la page Audit » et « rendu soigné » restent ouverts.

### 1d-2 Enrôlement et assistant

- **Paquet ajouté** : `qrcode-generator` 2.0.4 (MIT, sans dépendance, types inclus). Le QR code est dessiné en SVG inline depuis l'URI `otpauth://` (la CSP interdit les images `data:`), toujours sombre sur fond clair via des tokens fixes, y compris en thème sombre. Aucun service tiers : la clé ne quitte pas le navigateur.
- **Serveur, deux ajouts minimes** : `GET /api/v1/auth/me` renvoie `insecureHttp` (valeur de `BackupHub:Ui:AllowInsecureHttp`) ; `GET /api/v1/admin/server` (politique `Admin`) renvoie `{ publicUrl }`, l'option `BackupHub:PublicUrl` telle que configurée au démarrage. Tests : `ServerInfoTests`.
- **Étape « URL publiques »** : lecture seule. Elle compare l'adresse configurée à l'origine du navigateur et indique la variable de configuration à régler. Aucun réglage persisté n'existe (une URL modifiable depuis l'UI demanderait une migration et toucherait le certificat et les redirections : à décider dans une sous-étape serveur dédiée). Le nom de la variable est injecté par le code, pas écrit dans les fichiers de traduction (règle « aucun nom de produit en dur »).
- **Enrôlement** : `POST /2fa/setup` n'est demandé qu'une fois par enrôlement (une clé neuve à chaque appel : jamais de rechargement automatique). Les codes de récupération vivent en mémoire seulement (`recoveryCodes.ts`) : ni cache TanStack, ni stockage. La garde laisse l'écran ouvert tant qu'ils sont affichés, puis la personne confirme les avoir conservés. Un rechargement les perd ; en régénérer passe par `POST /2fa/recovery-codes`, dont l'écran n'existe pas encore.
- **Assistant (`/setup`, public)** : langue, administrateur (jeton, identifiant, mot de passe, confirmation, nom affiché), double authentification, URL publiques, marque. Il est ouvert tant que `GET /setup/status` répond, puis 404 : il ne continue que pour la session qu'il a ouverte. La progression (nom de l'étape seulement) est gardée dans `localStorage` pour reprendre après un rechargement. La page de connexion renvoie vers `/setup` quand le serveur n'a aucun compte. Les erreurs d'Identity sont traduites par leur code ; le front ne juge jamais le mot de passe (seule la confirmation est comparée côté client).
- **Étape « marque »** : nom du produit, accent et logo clair par `PUT /api/v1/admin/branding` et `PUT .../assets/light`, les mêmes hooks que Administration > Marque. Aucun endpoint de setup spécifique.
- **Bandeau HTTP pur** : dans le layout et dans les écrans d'authentification dès que `me` répond (enrôlement, assistant). Avant connexion (`me` répond 401) il n'apparaît pas : l'information n'est pas exposée anonymement, choix assumé.
- **Reste** : page Audit, E2E contre un vrai serveur (1d-3) ; écran de régénération des codes de récupération et réglage modifiable de l'URL publique, hors périmètre de la phase.

### 1d-3 Page Audit et E2E

- **Page Audit** : liste paginée (25 par page), plus récent d'abord, filtres de l'API : événement, résultat, période. Les filtres et la page vivent dans l'URL (lien partageable, bouton retour, et conservés par `returnTo` quand la session expire). Un jour « Au » compte en entier : le front envoie la borne exclusive du lendemain. Les 14 actions ont un libellé fr et en ; `auditApi.test.ts` compare la liste du front à l'énumération `AuditAction` du serveur (lecture du fichier C#), donc une action ajoutée côté serveur sans libellé fait échouer le test. Une action inconnue (serveur plus récent) s'affiche sous son nom brut.
- **Paquet ajouté** : `@playwright/test` 1.63.0 (Apache-2.0, version exacte pour correspondre à Chromium préinstallé dans l'environnement). `npm run e2e` : voir ci-dessous.
- **E2E contre un vrai serveur** (`src/web/e2e/`) : `global-setup.ts` démarre PostgreSQL (`postgres:18-alpine` via Docker), lance le vrai serveur (`dotnet run`, front buildé servi par `ASPNETCORE_WEBROOT`, HTTPS auto-signé), lit le jeton de setup dans les journaux et le transmet aux tests ; le démontage supprime conteneur, serveur et dossier de données. Les codes TOTP sont calculés en RFC 6238 avec `node:crypto` depuis la clé affichée par l'enrôlement. Scénarios : assistant complet avec jeton refusé puis accepté, enrôlement, codes de récupération, `/setup/status` en 404 ensuite ; page Audit ; marque sur la connexion ; code TOTP faux puis juste ; code de récupération utilisable une seule fois ; session expirée avec retour à la page et brouillon conservé ; connexion sur téléphone en clair et en sombre. Prérequis : Docker, SDK .NET, `npm run build` ; `E2E_NO_BUILD=1` évite de recompiler le serveur, `E2E_CHROMIUM_PATH` désigne un autre Chromium. Un job `e2e` de la CI exécute la suite.
- **Défaut trouvé par l'E2E, corrigé dans le client** : après la fin de session, une requête qui modifie quelque chose n'est pas refusée en 401 mais en 400 (`type: antiforgery`), car le jeton anti-forgery est lié à l'identité et refusé avant tout. Le client ne pouvait donc pas voir l'expiration. Il demande maintenant un jeton neuf et renvoie la requête une seule fois : avec une session vivante elle passe ; sans session le serveur répond 401, la vraie raison. Rien n'avait été exécuté par la première tentative, la répéter ne peut pas faire une action deux fois. Couvert par `client.test.ts` et l'E2E de session expirée.
- **Reste de la phase** : 1e (multi-tenant) uniquement.

### 1e Préparation multi-tenant

- **Migration de l'audit** : l'ajout de la colonne `TenantId` avec valeur par défaut ne déclenche pas d'`UPDATE` ligne à ligne et reste compatible avec le trigger append-only ; ne jamais contourner ce trigger.
- **Événements de plateforme** : les entrées d'audit sans tenant (démarrage en HTTP pur, connexion d'un compte inconnu) gardent `TenantId` nul ; en v1, l'administrateur du tenant par défaut les voit (opérateur de la plateforme). Le filtre de l'audit est `TenantId = tenant courant OU (TenantId nul ET tenant courant = tenant par défaut)`.
- **Migration `AddTenants`** : crée `Tenants` et y insère le tenant par défaut (identifiant fixe), puis ajoute `TenantId` à `AspNetUsers` (non nul) et `AuditEntries` (nullable) avec le tenant par défaut comme valeur par défaut de colonne. PostgreSQL range cette valeur dans le catalogue sans réécrire de ligne : aucun `UPDATE`, le trigger append-only n'est ni déclenché ni contourné (test : une base migrée jusqu'à la 1c, avec un utilisateur et une entrée d'audit, puis migrée à jour ; l'`UPDATE` reste refusé ensuite). La valeur par défaut est retirée à la fin de la migration : tout nouvel enregistrement doit nommer son tenant. Index d'audit préfixés par `TenantId`. Clés étrangères vers `Tenants` en `Restrict`.
- **Fermeture par défaut** : `ITenantContext.TenantId` lève `TenantNotResolvedException` sans tenant. Le contexte EF lit ce tenant à chaque requête (filtres globaux sur `ApplicationUser` et `AuditEntry`) : une requête sans tenant échoue au lieu de tout renvoyer. `ITenantScope.Enter` pose le tenant du scope une seule fois ; un second tenant est refusé.
- **Origine du tenant** : claim `tenant_id` ajoutée par `TenantClaimsPrincipalFactory`, donc recréée par la revalidation du security stamp (qui reconstruit le principal). Un middleware après l'authentification la pose dans le scope ; un cookie sans claim (session antérieure à la 1e) est refusé et la session fermée, avant même la vérification du stamp. À la connexion, personne n'est encore identifié : `IPlatformUserDirectory` renvoie le tenant du compte nommé (nom d'utilisateur unique sur l'instance), puis toutes les requêtes suivantes sont filtrées. Pour le second facteur, le tenant vient du compte désigné par le cookie protégé de l'étape mot de passe. L'assistant de premier démarrage crée l'administrateur dans le tenant par défaut. Aucun tenant ne vient d'un paramètre de requête.
- **Intercepteur d'enregistrement** (`TenantSaveChangesInterceptor`) : pose `TenantId` des entités ajoutées, refuse une entité d'un autre tenant, une modification ou suppression d'une entité qui n'est pas du tenant courant, et tout changement de `TenantId`. Un `TenantId` nullable laissé nul est un événement de plateforme (audit seulement).
- **Journal d'audit** : `EfAuditLog` rattache l'entrée au tenant résolu, ou la laisse sans tenant. Il écrit toujours par son propre contexte court, qui partage le `ITenantContext` du scope.
- **Données chiffrées** : `ITenantDataProtector` dérive une sous-clé par tenant et par usage (chaîne de purposes `BackupHub.TenantSecrets`, `TenantId`, usage) à partir des clés Data Protection de l'instance. Pas encore de secret réel à chiffrer : il sert aux phases 2 et 4.
- **Éléments volontairement sans filtre** : les tables de liaison d'Identity (rôles, claims, jetons, connexions de l'utilisateur) n'ont pas de `TenantId` et ne sont atteintes qu'à partir d'un utilisateur déjà filtré ; l'avertissement EF correspondant est désactivé avec ce commentaire. `Tenant`, `BrandSettings` et `BrandAsset` restent globaux (ADR-0014).
- **Écart avec `DATA-MODEL.md`** : le tenant par défaut est désigné par son identifiant fixe, pas par un indicateur `IsDefault` ; la fiche de `Tenant` a été corrigée.
- **Gestion de version** : le job `e2e` de CI et les lignes Playwright du `.gitignore` de la 1d-3, absents de `main` après la fusion de la 1d-3, sont livrés de nouveau avec cette sous-étape. L'E2E a été rejoué contre le serveur de la 1e (7 tests verts).
- **Reste à faire hors périmètre** : aucun écran n'appelle encore `POST /api/v1/auth/2fa/recovery-codes` (régénération) ; l'URL publique est en lecture seule (la modifier demandera une sous-étape serveur). La phase 02 (agents) tirera le tenant du certificat de l'agent.
