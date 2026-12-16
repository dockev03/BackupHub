# Notifications

Moteur de notifications de la phase 08 (F30, F31, F36) : des **canaux** (où envoyer), des **règles** (quoi, pour quels agents ou jobs, avec quel anti-rafale) et une **file d'envoi** persistante commune à tous les canaux. Tout se gère par l'API `/api/v1/notifications` (administrateur seulement) ; le front est la page `/notifications` (`UI.md`).

## Canaux

| Type (`type`) | Réglages | Secret | Envoi |
|---|---|---|---|
| `email` | `recipients` (10 adresses au plus) | aucun | Serveur SMTP unique d'Administration > E-mail ; HTML et texte brut aux couleurs de la marque |
| `webhook` | aucun | `url` | `POST` JSON, format ci-dessous |
| `discord` | aucun | `url` (webhook Discord) | `POST {"content": "...", "allowed_mentions": {"parse": []}}`, 2 000 caractères au plus, aucune mention |
| `slack` | aucun | `url` (webhook entrant) | `POST {"text": "..."}`, `&`, `<` et `>` échappés |
| `telegram` | `chatId` (numérique ou `@canal`) | `token` (jeton du bot) | `POST {base}/bot{token}/sendMessage`, texte brut sans mise en forme, aperçu des liens désactivé |
| `ntfy` | aucun | `url` (`https://serveur/sujet`), `token` facultatif | `POST` JSON à la racine du serveur (`topic`, `title`, `message`, `priority` 4 pour une erreur sinon 3, `tags`, `click`), jeton en `Authorization: Bearer` |
| `uptimeKuma` | aucun | `url` (URL de push du monitor) | `GET` sur l'URL, `status=up` ou `down`, `msg` (court, nettoyé), `ping` (durée du run en ms) |
| `healthchecks` | aucun | `url` (URL de ping du check) | `POST` sur l'URL après un succès, sur `URL/fail` après un échec |

- **Secrets** : l'URL et le jeton sont chiffrés avec la clé du tenant, jamais renvoyés par l'API ni écrits dans un journal. L'API renvoie seulement `hasUrl`, `urlHost` (l'hôte, sans chemin) et `hasToken`. Une mise à jour sans `url` ni `token` garde les valeurs en place ; `clearToken: true` retire le jeton.
- **Canal e-mail par défaut** : créé avec la première tâche, il porte les alertes cochées dans le formulaire des jobs ; il ne peut pas être supprimé. Un canal utilisé par une règle non plus (`409 channel_in_use`).
- **Test** : `POST /channels/{id}/test` envoie aussitôt un message de test. Réponse `200 {"sent": true}`, ou un problème : `409` avec `code` `no_recipient`, `smtp_not_configured` ou `private_network_blocked` ; `502` avec `code` `send_failed` sinon, le code précis (`connection_failed`, `timeout`, `redirect_refused_3xx`, `http_NNN`, `invalid_url`...) étant le `message` du problème.

### Bornes des canaux HTTP (S12)

- Délai de 10 s par appel, 64 Kio de réponse lus au plus, aucune redirection suivie (`redirect_refused_3xx`), aucun cookie.
- `BackupHub:Notifications:BlockPrivateNetworks` (faux par défaut, usage homelab) refuse les adresses privées, locales et de bouclage ; la vérification porte sur l'adresse effectivement connectée.
- Une réponse 4xx (hors 408 et 429), une redirection ou une URL invalide abandonnent l'envoi ; les autres erreurs sont retentées selon `BackupHub:Alerts:RetryDelays`.

## Format du webhook (version 1)

```json
{
  "version": 1,
  "event": "runFailed",
  "severity": "danger",
  "productName": "BackupHub",
  "subject": "[BackupHub] Échec de la sauvegarde Documents",
  "title": "Échec de la sauvegarde",
  "message": "La sauvegarde Documents sur vps-01 a échoué.",
  "link": "https://backups.example.org/runs?job=...&run=...",
  "sentAt": "2026-12-13T16:00:00+00:00",
  "items": [
    {
      "jobName": "Documents",
      "agentName": "vps-01",
      "jobId": "...",
      "runId": "...",
      "agentId": "...",
      "startedAt": "...",
      "finishedAt": "...",
      "error": "Fatal: repository at rclone:https://***@drive.example/repo is locked"
    }
  ]
}
```

- `event` : `runFailed`, `runSucceeded`, `jobLate`, `agentOffline`, `agentOnline`, `certificateExpiring`, `quotaNearlyFull`, `integrityFailed`, `restoreTestFailed`, `deletionRequested`, `anomaly`, `weeklyReport`, `recovered`, `test`.
- `severity` : `danger`, `warning`, `success` ou `info`.
- `productName`, `subject`, `title`, `message` suivent la marque et la langue de l'instance.
- `items` : un élément par occurrence (plusieurs quand une rafale est regroupée, 20 au plus). Les champs absents sont omis. Champs possibles : `jobName`, `agentName`, `jobId`, `runId`, `agentId`, `startedAt`, `finishedAt`, `durationMs`, `dataAddedBytes`, `totalBytesProcessed`, `error`, `lastSuccessAt`, `lateAfterMinutes`, `lastSeenAt`, `expiresAt`, `destinationId`, `destinationName`, `usedPercent`, `thresholdPercent`, `operationId`, `snapshotCount`, `effectiveAt`, `recoveredFrom` (`RunFailed` ou `JobLate` pour une reprise), `anomalyMetric` (`dataAdded` ou `duration`), `anomalyValue`, `anomalyUsual` (octets ou millisecondes), `anomalyRatio` (absent si l'habitude est nulle), `report` (rapport hebdomadaire, voir plus bas).
- `error` est toujours **nettoyé** : caractères de contrôle retirés, identifiants d'URL, valeurs de `password=`, `token=`, `secret=`, `api_key=`, en-têtes `Authorization` et longues suites ressemblant à des clés remplacés par `***`, 300 caractères au plus.
- Un champ ajouté plus tard ne change pas la version ; un champ retiré ou renommé la change.

## Règles

| Champ | Rôle |
|---|---|
| `event` | `runFailed`, `runSucceeded`, `jobLate`, `agentOffline`, `certificateExpiring`, `quotaNearlyFull`, `integrityFailed`, `restoreTestFailed`, `deletionRequested`, `anomaly`, `weeklyReport` (sans filtre : le rapport couvre tout le tenant) |
| `channelId` | Canal d'envoi |
| `filter` | `agentIds`, `groupIds` (groupes d'agents), `jobIds` ; vide = tout. Les listes se combinent (et) |
| `recipients` | Canal e-mail seulement : remplace les destinataires du canal |
| `threshold` | `agentOffline` : minutes (défaut 15, de 5 à 10 080) ; `certificateExpiring` : jours avant la fin (défaut 14, de 1 à 60) ; `quotaNearlyFull` : pourcentage (50 à 99, défaut : seuil du tenant) |
| `cooldownMinutes` | Délai minimal entre deux notifications identiques (même règle, événement et sujet), défaut 30, de 0 à 1 440 |
| `groupSeconds` | Fenêtre de regroupement d'une rafale en un seul message, défaut 0, jusqu'à 3 600 |
| `notifyRecovery` | `runFailed`, `jobLate`, `agentOffline` : prévient du retour à la normale (défaut vrai) |

- **Conditions** : un retard, un agent hors ligne, un certificat proche de sa fin ou un compte presque plein n'est signalé qu'une fois tant qu'il dure. Un échec ouvre aussi une condition quand la règle prévient de la reprise.
- **Reprise** : le succès suivant un échec ou un retard envoie une seule notification `recovered`, à la place de la notification de succès sur le même canal ; un agent revenu envoie `agentOnline`.
- **Monitors** (`uptimeKuma`, `healthchecks`) : une règle ne prend que `runSucceeded` ou `runFailed` et exactement un job ; ni délai minimal, ni regroupement, ni reprise. Le service externe alerte en l'absence de ping.
- **Règles d'un job** (F36) : les cases « Alertes e-mail » du formulaire de job sont trois règles appartenant au job (`ownerJobId`), sur le canal e-mail par défaut, sans délai minimal ni regroupement. Elles ne se modifient qu'avec le job (`409 rule_owned_by_job`) et disparaissent avec lui.

## Modèles (W03)

Chaque message est écrit par un **modèle Fluid** (syntaxe Liquid) choisi par événement, langue et type de canal. Seuls les modèles modifiés sont enregistrés ; sans modèle personnalisé, le modèle par défaut du serveur s'applique. La langue est celle de l'instance (`defaultLocale` de la marque).

| Type (`kind`) | Champs | Canaux |
|---|---|---|
| `email` | `subject` (une ligne, 500 caractères), `html` (64 Kio), `text` (16 Kio) | Canal e-mail, e-mail de test d'Administration > E-mail |
| `text` | `text` (16 Kio) | Discord, Slack, Telegram, ntfy (corps du message) |

Le webhook garde son format versionné ci-dessus, Uptime Kuma et Healthchecks leur ping court : ils n'ont pas de modèle. Le titre ntfy reste l'objet par défaut. Les bornes de chaque canal (2 000 caractères pour Discord...) et l'échappement de Slack s'appliquent au texte rendu.

**Modèles par défaut** : la mise en page HTML responsive et le texte brut des e-mails, et un texte court pour les messages ; ils sont les mêmes pour tous les événements et les deux langues, la formulation venant des variables `subject`, `title`, `intro` et `rows`, rédigées dans la langue de l'instance (`messages.fr.json`, `messages.en.json`) aux couleurs de la marque (`accent`, `accentForeground`).

**Variables** (chaînes et listes seulement) : `productName`, `lang`, `event`, `severity`, `statusLabel`, `statusColor`, `accent`, `accentForeground`, `subject`, `title`, `intro`, `count` (1, ou le nombre d'occurrences regroupées), `channel` (nom du canal pour un test), `link`, `linkLabel`, `footer`, `supportEmail`, `rows[]` (`label`, `value` : les lignes du tableau par défaut) et `items[]` (une par occurrence : `job`, `agent`, `destination`, `started`, `finished`, `duration`, `added`, `processed`, `error`, `lastSuccess`, `lateAfter`, `lastSeen`, `expires`, `usedPercent`, `thresholdPercent`, `snapshots`, `effectiveAt`, `recoveredFrom`). Une valeur absente est vide ; `error` est toujours nettoyé (S12).

**Isolation (S13)** :
- un modèle ne lit que ces variables : tout autre membre (`items[0].GetType`, `title.Length`, `brand`...) est vide ;
- balises retirées : `include`, `render`, `capture`, `liquid` ; plages `(a..b)` refusées (Fluid les construirait en entier) ; filtre `raw` refusé : en HTML, toute valeur est échappée ;
- un filtre inconnu est une erreur ; bornes : 20 000 étapes, 64 Kio par résultat de filtre, 256 Kio de message ;
- un modèle est vérifié avant d'être enregistré (syntaxe, puis rendu sur les données d'exemple) ; s'il échoue malgré tout à l'envoi, le modèle par défaut prend le relais et seul un avertissement est journalisé (événement, langue, type, raison ; jamais le source ni les valeurs).

**API** (administrateurs) :
- `GET /templates` : les 56 modèles, 14 événements en 2 langues et 2 types (`event`, `locale`, `kind`, `customized`, `updatedAt`) ;
- `GET /templates/{event}/{locale}/{kind}` : source en vigueur (`source`), source par défaut (`default`) et `variables` ; `404` pour un événement, une langue ou un type inconnu ;
- `PUT /templates/{event}/{locale}/{kind}` `{ subject?, html?, text }` : enregistre après vérification, sinon `400` avec l'erreur par champ (position comprise) ; audit `NotificationTemplateUpdated` ;
- `DELETE /templates/{event}/{locale}/{kind}` : retour au modèle par défaut ; audit `NotificationTemplateReset` ;
- `POST /templates/preview` `{ event, locale, kind, subject?, html?, text }` : rend une source non enregistrée sur des données d'exemple (job « Documents », agent « vps-01 »...) avec la marque en vigueur ; réponse `{ subject, html, text }` ou `400`.

## Anomalies (F35)

- À la fin de chaque sauvegarde réussie, le volume ajouté et la durée sont comparés aux 20 derniers runs réussis du job (5 au moins) : médiane et écart absolu médian (MAD).
- Anomalie si la valeur dépasse `médiane + facteur x échelle`, avec `échelle = max(MAD, 10 % de la médiane, plancher)` ; plancher : 16 Mio pour le volume, 60 s pour la durée. Le plancher évite les faux positifs d'un historique très régulier. Seuls les écarts vers le haut comptent (un volume en baisse n'est pas suspect).
- Facteur : réglage du tenant `anomalyFactor`, défaut 5, de 2 à 20.
- Chaque anomalie est gardée (`JobAnomaly`, une par run et par mesure) et publiée comme événement `anomaly` (sévérité `warning`), un par run au plus. Message explicite : « volume ajouté 15 fois supérieur à l'habitude (1,5 GiB pour environ 100 MiB d'ordinaire), vérifier un éventuel chiffrement massif de fichiers ».
- `GET /api/v1/anomalies?jobId=&limit=` (lecteurs et plus) : les plus récentes d'abord, 200 au plus.

## Rapport hebdomadaire (F33)

- Réglages du tenant : `GET`/`PUT /api/v1/notifications/settings` (administrateurs) : `reportDay` (`monday`...`sunday`, défaut `monday`), `reportHour` (0 à 23, défaut 8), `reportTimeZone` (IANA, défaut `Europe/Paris`), `anomalyFactor` ; la réponse donne aussi `lastReportAt` et `nextReportAt`. Changer l'horaire n'envoie rien tout de suite.
- Le balayage des conditions envoie le rapport à l'heure prévue (heure locale, changement d'heure compris), une seule fois par créneau, et jusqu'à 24 h après si le serveur était arrêté. Il couvre les 7 jours précédant le créneau.
- Le rapport passe par les règles : sans règle `weeklyReport` active, rien n'est envoyé. `POST /api/v1/notifications/report/send` l'envoie tout de suite sur les 7 derniers jours (`409 no_report_rule` sans règle), action journalisée.
- Contenu (élément `report` du webhook) : `periodStart`, `periodEnd`, `totals` (`agents`, `jobs`, `runsSucceeded`, `runsFailed`, `dataAddedBytes`, `anomalies`), `agents`, `jobs` (succès, échecs, volume, dernier succès, retard), `destinations` (espace occupé, part du quota), `anomalies` de la période, `actions` recommandées (`agentOffline`, `jobFailing`, `jobLate`, `quotaNearlyFull`, `checkAnomaly`). 50 éléments au plus par liste.

## File d'envoi

- `GET /api/v1/notifications/deliveries?limit=` : journal d'envoi (canal, événement, sujets, destinataires, statut `pending`, `sent` ou `failed`, tentatives, dernière erreur sous forme de code court).
- Un message en attente d'un canal supprimé ou désactivé est abandonné (`channel_deleted`, `channel_disabled`).
- Les messages envoyés ou abandonnés sont oubliés après `BackupHub:Alerts:HistoryRetention`.

## SMTP et seuils d'alerte

- `GET`, `PUT /api/v1/admin/email` (administrateurs) : réglages SMTP du tenant ; le mot de passe n'est jamais renvoyé. `POST /api/v1/admin/email/test` envoie un e-mail d'essai (`recipient`). `GET /api/v1/admin/email/outbox?limit=` liste les derniers e-mails (50 par défaut).
- `GET` (tout utilisateur connecté), `PUT /api/v1/settings/alerts` (administrateurs) : seuil d'avertissement de quota en pourcentage (`quotaWarningPercent`) et facteur de retard d'une sauvegarde (`lateFactor`).

## Réglages du serveur

Voir `DEPLOYMENT.md` : `BackupHub__Notifications__*` (canaux HTTP, surveillance) et `BackupHub__Alerts__*` (file d'envoi, SMTP, retards).
