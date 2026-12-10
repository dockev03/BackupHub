# ADR-0015 : Temps réel vers le navigateur par Server-Sent Events

- **Statut** : Accepté
- **Date** : 2026-12-08

## Contexte

L'UI doit refléter sans rechargement l'état des agents (en ligne, hors ligne, révoqué), puis la progression des jobs (phase 03). `ARCHITECTURE.md` laissait le choix entre Server-Sent Events (SSE) et SignalR côté navigateur. La phase 02 (sous-étape 2b-2b) en a besoin la première.

Le flux est **à sens unique** : le serveur annonce un changement, le navigateur relit l'état par l'API REST. Les actions de l'utilisateur passent déjà par l'API REST (cookie de session, antiforgery).

## Décision

1. **SSE** sur `GET /api/v1/events` (`text/event-stream`), servi par ASP.NET Core 10 (`TypedResults.ServerSentEvents`). **Aucun paquet ajouté**, ni côté serveur ni côté front (`EventSource` du navigateur).
2. **Mêmes garanties que l'API** : cookie de session avec second facteur, politique de lecture (`Reader`), tenant tiré de la session (S19). Un abonnement est lié à son tenant **dès l'inscription** : les événements d'un autre tenant n'entrent jamais dans son canal. Le tenant n'est pas envoyé au navigateur.
3. **Notifications, pas données** : un événement porte le type de changement et l'identifiant concerné (`agent` : `agentId`, `state`, `at`). Le front invalide les requêtes TanStack Query concernées et relit l'API, qui reste la seule source de vérité.
4. **Durée de vie bornée** : le serveur ferme chaque flux après `BackupHub:Ui:EventsStreamLifetime` (5 min par défaut). Le navigateur le rouvre seul, ce qui revérifie la session : une déconnexion ou une expiration de session s'applique au plus tard après ce délai. Un `ping` est envoyé toutes les 15 s pour les proxys.
5. **Ressources bornées** : `BackupHub:Ui:EventsStreamsPerUser` flux ouverts par utilisateur (5 par défaut, `429` au-delà) ; 64 événements en attente au plus par flux, les plus anciens étant abandonnés (le front relit de toute façon l'état complet).
6. **Mémoire du processus** : la diffusion est en mémoire (`IAgentEvents`), cohérente avec le registre des flux agents, lui aussi en mémoire. Une instance unique du serveur est le modèle de déploiement (ADR-0009).

## Amendement (2026-12-10, sous-étape 04e) : événement `run`

Le même flux porte désormais un second type d'événement, **`run`**, pour le démarrage, la progression et la fin d'un run (`PROTOCOL.md`, « Relais vers le navigateur »). Mêmes garanties que `agent` : tenant tiré de la session, abonnement lié au tenant dès l'inscription, 64 événements en attente au plus par type et par flux (les plus anciens abandonnés), diffusion en mémoire (`IRunLiveEvents`, distincte de `IAgentEvents` pour garder le contrat de présence inchangé). Ce n'est pas une exception à la règle « notifications, pas données » : la progression est un chiffre périssable, non stocké, qui ne contient ni nom de fichier ni message ; un `started` ou `finished` fait relire les listes par l'API. Le front garde la dernière progression dans le cache de requêtes, sans jamais l'interroger.

## Conséquences

- Pas de dépendance supplémentaire, protocole HTTP simple, compatible avec un reverse proxy optionnel à condition qu'il ne mette pas la réponse en tampon (en-tête `X-Accel-Buffering: no` envoyé, à vérifier dans la configuration du proxy).
- Un événement perdu (flux en cours de réouverture) n'a pas de conséquence durable : chaque réouverture et chaque événement provoquent une relecture de l'état par l'API.
- Plusieurs instances du serveur derrière un répartiteur demanderaient un bus partagé (PostgreSQL `LISTEN/NOTIFY` par exemple). Hors périmètre tant que le déploiement reste à instance unique.
- En HTTP/1.1, un navigateur limite le nombre de connexions par origine (6) : le plafond par utilisateur et la fermeture du flux à la sortie de l'interface évitent d'épuiser ces connexions. En HTTPS, le serveur parle HTTP/2 et la limite ne s'applique pas.

## Alternatives écartées

- **SignalR** : bidirectionnel et riche (groupes, reconnexion), mais paquet client npm supplémentaire, protocole plus lourd et canal bidirectionnel inutile ici : les commandes passent par l'API REST.
- **Interrogation périodique** (polling) : simple, mais latence de l'ordre de l'intervalle et charge proportionnelle au nombre d'onglets ouverts.
- **WebSocket brut** : bidirectionnel sans besoin, et reconnexion à réécrire côté front.
