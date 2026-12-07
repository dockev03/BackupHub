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
- Dockerfile serveur multi-stage (build front + build .NET), utilisateur non root ; `deploy/docker-compose.yml` avec PostgreSQL.

### Front
- Thème (sombre par défaut + clair), design tokens Tailwind, polices (voir `UI.md`).
- **Assistant de premier démarrage** (W06) : étapes langue, admin, TOTP, URL publiques, marque ; l'étape « première destination » est ajoutée en phase 04.
- Écran Administration > Marque avec aperçu en direct (W01, W02).
- Pages : connexion, saisie TOTP, utilisation d'un code de récupération, enrôlement TOTP obligatoire (QR code généré côté client depuis l'URI), affichage unique des codes de récupération.
- Layout applicatif : barre latérale, en-tête, pages vides « Tableau de bord », « Agents », « Jobs », « Exécutions », « Destinations », « Audit », « Paramètres ».
- Page Audit fonctionnelle (liste paginée, filtres simples).
- Gestion de session expirée (redirection propre vers la connexion).

## Hors périmètre

Passkeys/WebAuthn (prévu phase 10), gestion multi-utilisateurs (seul l'admin initial en v1 de cette phase).

## Critères d'acceptation

- [ ] `docker compose up` démarre serveur + base ; migrations appliquées automatiquement.
- [ ] UI joignable sur `https://<IP>:8443` sans reverse proxy ; `http://<IP>:8080` redirige ; certificat auto-signé conservé entre redémarrages.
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
- [ ] En-têtes de sécurité présents (test d'intégration).
- [ ] Événements de connexion visibles dans la page Audit.
- [ ] Rendu soigné en sombre et clair, utilisable sur mobile pour la connexion.
