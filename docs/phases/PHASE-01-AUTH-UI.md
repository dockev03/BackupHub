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

La phase compte plus de 6 fonctionnalités : elle est livrée en quatre sous-étapes regroupées par code touché. Les sous-étapes sont publiées en préversion ; `v0.1.0` marque la phase complète.

| Sous-étape | Code touché | Contenu | Version |
|---|---|---|---|
| 1a Socle serveur et déploiement | Server, Infrastructure, deploy, CI | Hébergement `/api/v1` et front (repli SPA), health checks, options typées ; EF Core + PostgreSQL et migrations au démarrage ; NET1 (HTTPS 8443, HTTP 8080, mode HTTP pur) ; `TrustedProxies` ; en-têtes de sécurité ; Dockerfile, docker-compose, `release.yml` | `v0.1.0-alpha.1` |
| 1b Authentification et audit (serveur) | Domain, Application, Infrastructure, Server | Identity et cookie, rôles ; TOTP et politique 2FA globale ; jeton et endpoints de setup ; lockout et rate limiting ; anti-forgery ; audit (`AuditEntry`, API paginée, entrée de démarrage en HTTP pur) | `v0.1.0-alpha.2` |
| 1c Marque (W01) | Infrastructure, Server, web | `IBrandProvider` et `GET /api/v1/branding` ; assets `/branding/*` ; API d'administration ; marque chargée depuis l'API, titre et favicon dynamiques ; écran Administration > Marque | `v0.1.0-alpha.3` |
| 1d Écrans d'authentification et coquille | web, E2E | Client API et session expirée ; connexion, TOTP, récupération ; enrôlement TOTP et codes ; assistant de premier démarrage (W06) ; layout et bandeau HTTP pur ; page Audit | `v0.1.0` |

## Hors périmètre

Passkeys/WebAuthn (prévu phase 10), gestion multi-utilisateurs (seul l'admin initial en v1 de cette phase).

## Critères d'acceptation

- [x] `docker compose up` démarre serveur + base ; migrations appliquées automatiquement. _(1a : `DatabaseTests`, smoke test CI `deploy/smoke-test.sh`.)_
- [x] UI joignable sur `https://<IP>:8443` sans reverse proxy ; `http://<IP>:8080` redirige ; certificat auto-signé conservé entre redémarrages. _(1a : `KestrelTests`, smoke test CI.)_
- [ ] Mode HTTP pur : connexion et TOTP fonctionnels, bandeau visible ; mode HTTPS : cookie `Secure` présent (tests).
- [ ] Derrière un reverse proxy de test, l'IP client réelle est journalisée uniquement si le proxy est déclaré de confiance.
- [ ] Le jeton de setup permet de dérouler l'assistant une seule fois ; `/api/v1/setup/*` renvoie 404 ensuite.
- [ ] Une marque personnalisée (nom, logo, accent) s'applique à la page de connexion, au titre et au favicon sans redémarrage.
- [ ] Un SVG contenant un script téléversé comme logo n'exécute rien (test).
- [ ] Un utilisateur authentifié par mot de passe sans TOTP ne peut appeler **aucun** endpoint hors enrôlement 2FA (test d'intégration parcourant tous les endpoints).
- [ ] Code TOTP invalide refusé, code valide accepté, fenêtre de tolérance par défaut d'Identity.
- [ ] Code de récupération utilisable une seule fois.
- [ ] Lockout déclenché après le nombre d'échecs configuré.
- [ ] Requête mutante sans jeton anti-forgery refusée.
- [x] En-têtes de sécurité présents (test d'intégration). _(1a : `SecurityHeadersTests`.)_
- [ ] Événements de connexion visibles dans la page Audit.
- [ ] Rendu soigné en sombre et clair, utilisable sur mobile pour la connexion.

## Notes de réalisation

### 1a Socle serveur et déploiement

- **Configuration** : sections `BackupHub` (`PublicUrl`, `DataDirectory`, `TrustedProxies`) et `BackupHub:Ui` (`HttpsPort`, `HttpPort`, `AllowInsecureHttp`, `Tls:CertificatePath`, `Tls:KeyPath`, `Tls:SubjectAltNames`), validées au démarrage. Les listes sont des chaînes séparées par des virgules (plus simples en variables d'environnement).
- **Certificat auto-signé** : ECDSA P-256, 825 jours, régénéré 30 jours avant expiration ou si les noms configurés changent ; sujet `CN=<premier nom>` (aucun nom de produit). Clé en `0600`, dossier en `0700`.
- **Redirection HTTP** : 307 vers le port HTTPS de `PublicUrl` s'il est en HTTPS (Docker peut remapper les ports), sinon vers `HttpsPort`.
- **CSP** : `style-src 'self'` sans `unsafe-inline` suffit (React et framer-motion passent par le CSSOM). Vite n'intègre plus les polices en `data:` pour respecter `font-src 'self'`. Vérifié dans Chromium sur l'image Docker : aucune violation.
- **Image** : IL portable publié une seule fois, image finale `aspnet:10.0-noble-chiseled` sans shell ; healthcheck par `--health-probe` (certificat épinglé). Build arm64 vérifié sans émulation.
- **Tests** : Testcontainers PostgreSQL 18 ; les tests qui en dépendent portent le trait `Category=RequiresDocker` et sont exclus du job Windows (pas de conteneurs Linux sur ses runners).
- **Écarts assumés** : volumes Docker nommés au lieu de dossiers `./data/*` (décision C7) ; `postgres:18` monté sur `/var/lib/postgresql` (C8) ; le critère « IP réelle derrière un proxy de confiance » sera vérifié de bout en bout en 1b avec l'audit (1a teste la configuration de `ForwardedHeaders`).
