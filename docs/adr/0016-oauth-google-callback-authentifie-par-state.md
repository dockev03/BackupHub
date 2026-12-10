# ADR-0016 : Callback OAuth Google authentifié par le `state`

- **Statut** : Accepté
- **Date** : 2026-12-10

## Contexte

Le flux OAuth intégré renvoie l'administrateur de Google vers `https://<domaine-ui>/api/v1/destinations/oauth/callback?code=...&state=...`. Cette redirection est une navigation **inter-sites** : le cookie de session est en `SameSite=Strict` (SECURITY S1), le navigateur ne l'envoie donc pas. Au callback, le serveur ne connaît ni l'utilisateur ni le tenant par la session.

SECURITY S19 exige que le tenant vienne de la session ou du certificat, jamais de la requête.

## Décision

1. Le callback est **anonyme** et authentifié par le seul `state`.
2. Le `state` est produit par `POST /api/v1/destinations/{id}/oauth/start` (session valide, administrateur) : un jeton ASP.NET Core Data Protection (purpose `destination-oauth`, clés du serveur) contenant l'identifiant de la destination, le tenant, l'utilisateur, un nonce aléatoire de 128 bits et une expiration à 10 minutes. Il n'est pas lisible ni forgeable sans les clés du serveur.
3. L'usage est **unique** : le hash SHA-256 du nonce est stocké sur la destination au démarrage et effacé dès le premier callback traité, valide ou non. Un `state` rejoué est refusé.
4. Le tenant n'entre dans le scope qu'**après** validation du `state` (signature, expiration, nonce, destination retrouvée dans ce tenant). Un `state` invalide ne donne accès à aucune donnée.
5. Aucun détail venant de Google n'est reflété : le callback répond par une redirection vers un chemin relatif fixe (`/destinations?oauth=ok|error&id=...`) avec un code d'erreur stable (`state_invalid`, `denied`, `exchange_failed`, `no_refresh_token`). Pas de redirection ouverte.
6. Le callback est soumis à la limitation de débit des routes d'authentification et audité (`DestinationAuthorized`, `DestinationAuthorizationFailed`).

## Conséquences

- Exception documentée à S19 : le tenant vient d'un jeton signé par le serveur lui-même à partir de la session, pas d'un champ libre de la requête. Un test d'intégration couvre le `state` forgé, expiré, rejoué et d'un autre tenant.
- Le cookie reste en `SameSite=Strict` : aucun affaiblissement de la session.
- Les clés Data Protection du serveur protègent à la fois les secrets et les `state` ; leur perte invalide les deux (documenté dans `DEPLOYMENT.md`).

## Alternatives écartées

- **Cookie de session en `SameSite=Lax`** : affaiblit la protection CSRF de toute l'application pour un seul endpoint.
- **Callback avec session obligatoire et page intermédiaire** : l'utilisateur passerait par une page « finaliser » portant le code Google dans l'URL du front, ce qui expose le code à l'historique et au `Referer`.
- **Tenant déduit du seul identifiant de destination** : demanderait une recherche sans filtre de tenant, interdite par S19.
