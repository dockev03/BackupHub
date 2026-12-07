# Phase 00 : Fondations

## Objectif

Mettre en place la solution, l'outillage et la CI, et **valider par un spike** le choix technique le plus risqué : gRPC bidirectionnel avec mTLS terminé par Kestrel, client .NET sous Linux et Windows.

## Périmètre

1. Solution `BackupHub.sln` avec les projets décrits dans `CLAUDE.md` (vides ou minimaux).
2. `Directory.Build.props` : `net10.0`, nullable, `TreatWarningsAsErrors`, analyzers, `LangVersion` latest.
3. `Directory.Packages.props` (Central Package Management).
4. `.editorconfig`, `.gitignore` (inclut `*.pfx`, `*.key`, `*.pem`, `.env`, `agent.json` hors exemples, `data/`).
5. Projet `src/web` initialisé : Vite + React + TypeScript strict + Tailwind + shadcn/ui, ESLint, Prettier, Vitest.
6. Projet `BackupHub.Contracts` avec un premier `.proto` minimal (`Ping`).
7. **Spike mTLS** (dans `spikes/grpc-mtls/`, supprimable ensuite) :
   - CA de test générée en code (`System.Security.Cryptography.X509Certificates.CertificateRequest`).
   - Serveur Kestrel exposant un service gRPC sur un port dédié, `ClientCertificateMode.AllowCertificate`, avec un RPC accessible sans certificat et un RPC exigeant un certificat signé par la CA.
   - Client console ouvrant un flux bidirectionnel, coupant/rétablissant la connexion.
   - Vérifier aussi la faisabilité d'une publication **self-contained single-file** du client (et noter si Native AOT est réaliste avec gRPC ; ce n'est pas un prérequis).
8. Workflow GitHub Actions `ci.yml` : restore, build, tests .NET, build et tests du front.
9. Workflow `security.yml` : scan Trivy du dépôt (mode `fs`).
10. **Socle marque blanche** (W01, W02) : dossier `branding/default/` (`brand.json`, logos provisoires), design tokens en variables CSS consommés par Tailwind et shadcn/ui, hook `useBrand()` alimenté par un fichier statique en attendant l'API (phase 01).
11. **Socle i18n** (F46) : react-i18next, fichiers `fr` et `en`, test vérifiant la parité des clés, règle ESLint ou test interdisant les chaînes visibles en dur dans les composants.
12. Fichier `LICENSE` (MIT) et en-tête de licence dans le README ; vérification automatique des licences des dépendances (.NET et npm) en CI, échec si GPL/AGPL.

## Hors périmètre

Toute logique métier, base de données, authentification.

## Critères d'acceptation

- [ ] `dotnet build` et `dotnet test` verts à la racine.
- [ ] `npm run build`, `npm run lint`, `npm test` verts dans `src/web`.
- [ ] CI verte sur une PR de test.
- [ ] Spike : le RPC protégé refuse un client sans certificat et un client avec certificat non signé par la CA ; accepte un client avec certificat valide.
- [ ] Spike : le flux survit à une coupure réseau simulée avec reconnexion côté client.
- [ ] Tokens de `DESIGN-SYSTEM.md` implémentés (clair et sombre) ; composants de base (`Card`, `HeroCard`, `KpiStat`, `PillNav`, `Pill`, `IconButton`, `StatusBadge`) dans une page de démonstration fidèle à `docs/design/dashboard-reference.html`.
- [ ] Changer la couleur d'accent et le nom dans `brand.json` modifie l'UI de démonstration sans toucher au code.
- [ ] Basculer FR/EN modifie tous les textes de la page de démonstration ; test de parité des clés vert.
- [ ] Contrôle des licences en CI opérationnel.
- [ ] Conclusions du spike consignées dans `docs/adr/0002-communication-agents.md` (section « Validation »), y compris la décision sur Native AOT.
