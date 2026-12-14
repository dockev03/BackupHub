# ADR-0017 : Export et import chiffrés de la configuration

- **Statut** : Accepté
- **Date** : 2026-12-14

## Contexte

F45 demande d'exporter la configuration d'une instance (marque, destinations, jobs, modèles, notifications, groupes) dans un fichier protégé par une phrase de passe, avec ou sans secrets, puis de l'importer sur la même instance ou sur une instance vierge, avec un aperçu des différences et le choix entre fusion et remplacement.

Le fichier peut contenir les mots de passe Restic et les tokens Google : c'est un secret au même titre que la base. Il quitte le serveur, peut être stocké n'importe où et sera relu par une version ultérieure du serveur.

## Décision

1. **Format du fichier** (`.bhcfg`) : en-tête de 44 octets en clair puis le contenu chiffré.
   - En-tête : magie `BHCF`, version de format (1), identifiant de KDF (1 = Argon2id v1.3), mémoire en Kio et itérations (uint32 gros-boutiste), parallélisme (1 octet), drapeaux (bit 0 = secrets inclus, tout autre bit refuse le fichier), sel (16 octets), nonce (12 octets).
   - Contenu : JSON compressé en gzip, chiffré en AES-256-GCM, suivi du tag de 16 octets. **L'en-tête entier est la donnée associée** : modifier le coût, les drapeaux, le sel ou le nonce fait échouer le déchiffrement.
2. **Dérivation de clé** : Argon2id (BouncyCastle.Cryptography 2.7.0, MIT), 64 Mio, 3 itérations, parallélisme 4 à l'export. À la lecture, le coût est borné (19 à 256 Mio, 1 à 10 itérations, 1 à 8 voies) : un fichier forgé ne peut pas épuiser la mémoire du serveur. Clé et contenu en clair effacés de la mémoire après usage.
3. **Phrase de passe** : 12 à 1024 caractères, sans caractère de contrôle, utilisée en UTF-8 telle que saisie (le serveur tourne en globalisation invariante : pas de normalisation Unicode). Jamais stockée, journalisée ni renvoyée.
4. **Erreurs indistinctes** : une mauvaise phrase de passe et un fichier altéré donnent la même réponse (`invalid_file_or_passphrase`). Un fichier qui n'est pas un export donne `invalid_file`, une version inconnue `unsupported_version`.
5. **Limites** : 16 Mio de fichier, 64 Mio une fois décompressé (bombe de compression refusée), 1 opération à la fois par tenant (`configuration_busy`).
6. **Contenu** (schéma 1) : marque (surcharges et images), destinations, dépôts (chemin, intégrité, mot de passe), instances de bases, jobs, modèles de jobs, canaux, règles (hors règles propres à un job, recréées avec lui), modèles de messages, paramètres de notification, SMTP, seuils d'alerte, groupes et étiquettes d'agents, et la liste des agents référencés (identifiant, nom, hôte) pour les faire correspondre.
7. **Exclu** : la CA et les certificats, les comptes utilisateurs, les agents eux-mêmes, l'historique (exécutions, snapshots, audit, livraisons), la protection contre la suppression (F26 : une importation ne doit pas pouvoir l'affaiblir).
8. **Sans secrets** : ni identifiants OAuth, ni tokens, ni mots de passe de dépôt, de base ou SMTP, ni URL ou token de canal. Une destination nouvelle sans secrets est ignorée (pas de saisie ultérieure possible), ainsi que ses dépôts et jobs ; un dépôt absent de la cible sans mot de passe est ignoré, ainsi que ses jobs ; un canal nouveau est créé désactivé, à compléter.
9. **Correspondance** : par identifiant, puis par clé naturelle (nom, ou agent et nom, ou événement, langue et type). Un agent se retrouve par son identifiant parmi les agents actifs ou par une table de correspondance fournie à l'import ; un agent non résolu fait ignorer ses éléments (listés dans l'aperçu). Une règle dont un filtre ne se résout pas est ignorée : elle ne doit jamais s'élargir.
10. **Validation** : chaque élément passe par les règles de son API (domaine, racines et hooks déclarés par l'agent, conteneurs découverts, limites, noms uniques). Un dépôt existant au mot de passe ou au chemin différent est un conflit.
11. **Aperçu puis import** : l'aperçu applique tout dans une transaction puis l'annule ; il renvoie les ajouts, modifications (noms des champs seulement, `secret` pour un secret), suppressions, éléments ignorés et conflits, plus une empreinte (SHA-256 du fichier, de la configuration cible, du mode et des éléments). L'import refait le même calcul et ne valide la transaction que **sans conflit et avec la même empreinte** (sinon `import_conflicts` ou `import_preview_stale`, rien n'est écrit).
12. **Remplacement** : supprime ce qui n'est pas dans le fichier, dans les seuls types exportés ; jamais un dépôt, un modèle fourni ni le canal par défaut.
13. **Sécurité de l'API** : administrateurs, anti-CSRF, limitation de débit des routes d'authentification, `Cache-Control: no-store`. Code TOTP redemandé pour exporter avec secrets et pour importer (un mauvais code compte pour le verrouillage). Audit `ConfigurationExported`, `ConfigurationImportPreviewed`, `ConfigurationImported` avec des compteurs et un code de raison, jamais la phrase de passe, un nom ni un contenu.
14. **Isolation** (S19) : lecture et écriture dans le tenant de la session ; un élément créé reçoit un nouvel identifiant, jamais celui du fichier.

## Conséquences

- Un export avec secrets se protège comme une sauvegarde de la base : sa sécurité repose sur la phrase de passe, d'où le coût Argon2id et la longueur minimale.
- La marque est globale en v1 (ADR-0009) : importer une marque la change pour toute l'instance.
- Faire évoluer le schéma exige d'incrémenter `schemaVersion` et de garder la lecture de la version 1.
- BouncyCastle sert aussi à Ed25519 pour les mises à jour signées (F41).

## Alternatives écartées

- **PBKDF2** (disponible dans .NET) : résistance bien plus faible aux attaques par GPU qu'Argon2id.
- **Format standard (age, ZIP chiffré)** : dépendance supplémentaire ou chiffrement faible pour le ZIP ; le format maison reste court et entièrement testé.
- **Import partiel en cas de conflit** : un état intermédiaire est difficile à comprendre et à corriger ; le tout ou rien est plus sûr.
