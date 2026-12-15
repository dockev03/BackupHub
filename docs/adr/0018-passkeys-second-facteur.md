# ADR-0018 : Passkeys (WebAuthn) en second facteur

- **Statut** : Accepté
- **Date** : 2026-12-15

## Contexte

ADR-0006 prévoit les passkeys en phase 10, en option à côté du TOTP obligatoire (SECURITY.md S1). L'interface est souvent ouverte par `http(s)://<IP>:<port>` (ADR-0012), alors que WebAuthn exige un contexte sécurisé et refuse une adresse IP comme identifiant de site (RP ID). ASP.NET Core Identity 10 fournit nativement la vérification WebAuthn (`IPasskeyHandler`) et le stockage des passkeys (schéma Identity version 3).

## Décision

- **Second facteur seulement** : une passkey remplace le code TOTP à la 2e étape, après le mot de passe. Pas de connexion sans mot de passe (`SignInManager.PasskeySignInAsync` n'est pas utilisé).
- Le **TOTP reste obligatoire** : une passkey ne s'ajoute qu'à un compte enrôlé, et ajouter ou supprimer une passkey exige le code TOTP du moment (un faux code compte pour le verrouillage). Le changement met à jour le security stamp : les autres sessions du compte sont fermées.
- Vérification par **Identity 10** (`IPasskeyHandler`), sans paquet tiers. L'état de cérémonie (challenge) est gardé dans un cookie court (5 min), protégé, `HttpOnly`, `SameSite=Strict`, lié à un utilisateur et à un usage, et **à usage unique** (nonce mémorisé une fois consommé). La clé présentée doit appartenir au compte de l'étape mot de passe ; un échec compte pour le verrouillage.
- Paramètres : attestation `none` (pas de contrôle du fabricant), vérification de l'utilisateur et clé résidente `preferred`, 10 passkeys au plus par compte, nom de 1 à 64 caractères.
- **Disponibilité** : HTTPS (ou `localhost`) et un **nom d'hôte**, jamais une adresse IP. `BackupHub:Auth:Passkeys:ServerDomain` fixe le domaine (RP ID) ; vide, c'est le nom d'hôte de la requête. Ailleurs, le serveur répond `409 passkeys_unavailable` et l'interface l'explique.

## Conséquences

- Les passkeys sont liées au domaine : changer le nom d'accès (ou `ServerDomain`) rend les passkeys existantes inutilisables, le TOTP reste disponible.
- Une installation accédée seulement par IP n'a pas de passkeys ; le TOTP suffit (S1).
- Le schéma Identity passe en version 3 (table `AspNetUserPasskeys`, migration `AddUserPasskeys`) ; le contexte EF fixe cette version même construit hors de l'application, pour un modèle identique partout.
- L'état consommé est gardé en mémoire : suffisant pour une instance unique (ADR-0009).

## Alternatives écartées

- **Connexion sans mot de passe** (passkey seule) : réduirait l'authentification à un facteur si l'appareil est compromis ; écartée pour la v1.
- **Bibliothèque tierce** (Fido2NetLib, SimpleWebAuthn) : inutile avec Identity 10 et la petite conversion base64url côté navigateur.
- **Vérification de l'attestation** (MDS FIDO) : complexité et dépendance réseau sans bénéfice pour un outil auto-hébergé.
