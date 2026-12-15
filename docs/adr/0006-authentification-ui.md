# ADR-0006 : Authentification de l'interface avec second facteur obligatoire

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

L'interface donne un contrôle étendu sur toutes les machines. La double authentification est une exigence.

## Décision

- ASP.NET Core Identity avec cookie de session (pas de JWT côté navigateur).
- **TOTP obligatoire** pour tout compte ; passkeys/WebAuthn ajoutées en phase 10 comme second facteur à la place du code (ADR-0018).
- Pas d'inscription publique ; premier compte via jeton de setup à usage unique.
- Ré-authentification 2FA pour les actions critiques.

## Conséquences

- Aucune dépendance à un fournisseur d'identité externe.
- Une évolution future vers OIDC (Authelia, Authentik, Keycloak) reste possible en ajoutant un schéma d'authentification externe.

## Alternatives écartées

- **Déléguer au reverse proxy (Authelia/Authentik)** : bonne option, mais ajoute un composant obligatoire et rend l'application dépendante de son déploiement.
