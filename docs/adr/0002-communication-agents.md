# ADR-0002 : gRPC bidirectionnel initié par l'agent, mTLS terminé par Kestrel

- **Statut** : Accepté (validé par le spike de la phase 00, voir « Validation »)
- **Date** : 2026-12-07

## Contexte

Les agents tournent derrière des NAT et pare-feu variés. Le serveur doit pouvoir leur envoyer des requêtes (lister un dossier, lancer un job) et recevoir des événements en temps réel. L'authentification des agents doit être forte et révocable.

## Décision

- L'agent ouvre et maintient un flux **gRPC bidirectionnel** (`AgentGateway.Connect`) vers le serveur.
- Authentification par **certificat client (mTLS)** émis par une CA interne lors de l'enrôlement.
- Le TLS du canal agents est **terminé par Kestrel** sur un port dédié, pas par le reverse proxy de l'UI (sinon le certificat client est perdu). Un proxy en TCP passthrough reste possible.
- Contrat dans `BackupHub.Contracts` (fichiers `.proto`), documenté dans `PROTOCOL.md`.

## Conséquences

- Aucun port entrant sur les machines sauvegardées.
- Contrat fortement typé partagé serveur/agent.
- Deux points d'exposition sur le serveur (UI via proxy, gRPC direct).
- Gestion explicite de la corrélation requête/réponse sur le flux.

## Alternatives écartées

- **SignalR/WebSocket** : passe plus facilement derrière un proxy HTTP, mais mTLS moins naturel, typage plus faible.
- **Agent exposant une API** : ports entrants sur chaque machine, surface d'attaque élargie.
- **Polling HTTP** : latence et charge inutiles pour le navigateur de fichiers.

## Validation

Spike réalisé en phase 00 dans `spikes/grpc-mtls/` (.NET 10, Grpc.AspNetCore 2.85). Tous les résultats ci-dessous sont couverts par des tests automatisés (`Spike.Tests`), exécutés en CI sous Linux et Windows.

### Résultats

| Scénario | Résultat |
|---|---|
| RPC public (`PublicPing`) sans certificat client | Accepté |
| RPC protégé sans certificat | Refusé, `Unauthenticated` |
| Certificat émis par une autre CA | Refusé, `Unauthenticated` |
| Certificat d'une CA imposteur reprenant le même nom | Refusé, `Unauthenticated` (seule la chaîne de signature compte) |
| Certificat expiré émis par la bonne CA | Refusé, `Unauthenticated` |
| Certificat valide | Accepté, identité (CN) disponible côté serveur |
| Serveur présentant une chaîne non émise par la CA épinglée | Refusé par le client (`Unavailable` ou `Internal` selon la plateforme) |
| Coupure réseau (connexions réinitialisées, nouvelles connexions refusées), puis retour | Reconnexion automatique, le flux reprend |
| Trois coupures successives | Quatre sessions ouvertes, aucune intervention |

### Choix d'implémentation validés

- **TLS** : Kestrel, port dédié, HTTP/2 uniquement, `ClientCertificateMode.AllowCertificate`. La validation au niveau TLS est désactivée (`ClientCertificateValidation` renvoie `true`) et **déléguée au gestionnaire d'authentification par certificat** d'ASP.NET Core, configuré en `X509ChainTrustMode.CustomRootTrust` avec la seule CA interne : le magasin de confiance de l'OS n'est jamais utilisé. Sans cette délégation, Kestrel valide contre le magasin système et coupe la connexion, ce qui rend aussi l'enrôlement inaccessible.
- **Code de refus** : le gestionnaire répond 403 par défaut (`PermissionDenied`). Le challenge est surchargé en 401 pour obtenir `Unauthenticated`, que l'agent traite comme **fatal** (pas de boucle de reconnexion avec un certificat refusé).
- **Client** : le certificat serveur est épinglé sur la CA interne (`RemoteCertificateValidationCallback` + `CustomRootTrust`). Keepalive HTTP/2 (15 s, timeout 5 s) pour détecter les connexions à moitié ouvertes derrière un NAT. Reconnexion avec backoff exponentiel plafonné et gigue de 20 %.
- **Windows** : les clés éphémères produites par `CertificateRequest` ne sont pas utilisables par SChannel. Tout certificat avec clé privée passe par un aller-retour PKCS#12 (`X509CertificateLoader.LoadPkcs12`). À reprendre tel quel pour la CA interne (phase 02), où les clés seront de toute façon persistées.
- **Linux et Windows** : les 11 tests du spike passent sur les deux plateformes (runners GitHub `ubuntu-latest` et `windows-latest`). La suite dure environ 3 s sous Linux contre 19 s sous Windows : la détection de coupure et la reconnexion y sont plus lentes. Point à mesurer en phase 02 (délai de reconnexion d'un agent Windows), sans remettre en cause la décision.
- **Révocation** : `X509RevocationMode.NoCheck` dans le spike. En phase 02, la révocation d'un agent passera par la base (empreinte du certificat vérifiée à la connexion), pas par CRL/OCSP.

### Publication de l'agent

Mesures sur le client du spike (linux-x64, Release) :

| Mode | Taille | Mémoire résidente (flux ouvert) | Avertissements |
|---|---|---|---|
| Self-contained, single-file, trimmed, compressé | 14 Mo (12 Mo win-x64) | ~41 Mo | Aucun |
| Native AOT | 8 Mo | ~20 Mo | Aucun |

Les deux modes ont été vérifiés de bout en bout contre le serveur du spike (ping public, ping protégé, flux bidirectionnel ; refus avec un certificat d'une autre CA).

### Décision sur Native AOT

- **Retenu pour la phase 02 : self-contained single-file trimmed**. Il couvre le besoin (un seul binaire, pas de runtime à installer), se produit pour toutes les cibles depuis un seul runner Linux et reste compatible avec tout l'écosystème .NET.
- **Native AOT : réaliste, non prérequis.** gRPC client et Protobuf fonctionnent en AOT sans avertissement, avec un gain net (taille divisée par 1,7, mémoire par 2). Contreparties : pas de compilation croisée entre OS (un runner par OS et par architecture, chaîne `clang` pour linux-arm64), et toutes les dépendances de l'agent (configuration, JSON, hôte de service) doivent être compatibles AOT (générateurs de source). L'agent sera écrit pour rester compatible AOT (`IsAotCompatible`, analyseurs de trimming actifs) ; la bascule sera réévaluée en phase 10 (release).
- **État à la v1.0** : l'agent est publié en self-contained single-file compressé, **non élagué** (`deploy/agent/package.sh`, voir aussi ADR-0011). Ni l'élagage ni la compatibilité AOT (`IsAotCompatible`) n'ont été activés ; Native AOT n'est pas retenu pour la v1.0.

### Complément (phase 02, sous-étape 2a-1)

Sous Linux, Kestrel (via `SslStreamCertificateContext`) n'envoie pas la racine auto-signée dans la chaîne TLS, même fournie dans `ServerCertificateChain` : l'agent ne peut pas y lire la CA pour en vérifier l'empreinte avant l'enrôlement. Le certificat du canal agents embarque donc la CA dans une extension privée non critique ; procédure décrite dans `PROTOCOL.md` (« Vérification de la CA avant l'envoi du jeton »).

