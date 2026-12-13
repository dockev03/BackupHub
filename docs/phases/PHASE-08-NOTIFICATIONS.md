# Phase 08 : Notifications, rapports et anomalies

Fonctionnalités : F30, F31, F33, F35, W03.

## Objectif

Être prévenu de ce qui compte, sans bruit, avec des messages aux couleurs de la marque.

## Périmètre

### Reprise des alertes e-mail par tâche
- Les cases par job de la phase 05 (F36) deviennent des règles du moteur de notifications ; comportement identique pour l'utilisateur, migration automatique.

### Canaux (F30, F31)
- SMTP (MailKit), webhook générique (JSON documenté), Discord, Slack, Telegram, ntfy, Uptime Kuma push, Healthchecks (ping de succès, ping d'échec).
- Configuration chiffrée, bouton « Envoyer un test ».
- Envoi asynchrone avec file persistante, reprises avec backoff, journal d'envoi.

### Règles
- Événements : run en échec, reprise après échec, job en retard, agent hors ligne depuis X min, certificat proche de l'expiration, quota proche, intégrité en échec, test de restauration en échec, anomalie, suppression demandée.
- Filtre par agent, groupe ou job ; anti-rafale (regroupement, délai minimal entre deux notifications identiques).
- Uptime Kuma / Healthchecks : un monitor par job, ping à chaque succès (le service externe alerte en l'absence de ping).

### Modèles (W03)
- Modèles Fluid par événement, langue et canal ; modèles par défaut FR/EN aux couleurs de la marque (e-mail HTML responsive + texte brut).
- Éditeur avec aperçu sur données d'exemple, réinitialisation au modèle par défaut.

### Rapport hebdomadaire (F33)
- Job interne du serveur (jour et heure configurables) : synthèse par agent et par job, volumes, succès/échecs, espace, anomalies, actions recommandées.

### Détection d'anomalies (F35)
- Référence par job : médiane et écart absolu médian du volume ajouté et de la durée sur les 20 derniers runs réussis.
- Anomalie si l'écart dépasse un seuil configurable (défaut : 5 fois l'écart absolu médian) après au moins 5 runs.
- Message explicite (« volume ajouté 14 fois supérieur à l'habitude, vérifier un éventuel chiffrement massif de fichiers »).

## Notes de réalisation (08a)

Détail des formats et des réglages : `docs/NOTIFICATIONS.md`.

- **File unique** : `NotificationDelivery` remplace `MailMessage` (05c) pour tous les canaux ; reprises selon `BackupHub:Alerts:RetryDelays`, journal gardé `HistoryRetention`. Les e-mails en attente et l'historique sont repris par la migration `AddNotifications`.
- **Un seul serveur SMTP** (Administration > E-mail) : le canal e-mail ne porte que des destinataires. Un canal e-mail par défaut (« E-mail »), non supprimable, est créé au besoin.
- **Alertes par tâche (F36)** : les trois cases du formulaire de job deviennent trois règles appartenant au job (`OwnerJobId`), sur le canal e-mail par défaut, sans délai minimal ni regroupement ; elles ne se modifient qu'avec le job. Comportement visible inchangé, à une exception près, voulue : la case « En cas d'échec » abonne aussi à la reprise après un échec (avant : seulement après un retard).
- **Reprise** : un échec ou un retard ouvre une condition par règle et par sujet ; le succès suivant la ferme et envoie une seule reprise, qui remplace la notification de succès sur le même canal. Un agent hors ligne revient de la même façon (`agentOnline`).
- **Conditions surveillées** (balayage toutes les `BackupHub:Notifications:SweepInterval`) : agent hors ligne (défaut 15 min, de 5 min à 7 jours), certificat courant de l'agent proche de sa fin (défaut 14 jours, 1 à 60), espace du compte de la destination (seuil de la règle, sinon celui du tenant). Chacune n'est signalée qu'une fois tant qu'elle dure.
- **Anti-rafale** : délai minimal entre deux notifications identiques (règle, événement, sujet ; défaut 30 min, 0 à 1 440) et regroupement des notifications d'une rafale en un message (0 à 3 600 s, 20 éléments au plus).
- **Uptime Kuma, Healthchecks** : une règle de monitor ne prend que `runSucceeded` ou `runFailed` et exactement un job ; ni délai, ni regroupement, ni reprise.
- **Événements différés** : l'anomalie (F35) est arrivée avec 08b-2.

### Notes de réalisation (08a-4, front)

- Page `/notifications` (onglets Canaux, Règles, Journal d'envoi), module `src/web/src/notifications/` ; description des écrans dans `docs/UI.md`. Aucune nouvelle dépendance.
- L'API de test d'envoi répond `502` avec `code: send_failed` et le code précis dans `message` (`http_503`, `timeout`...), seuls `no_recipient`, `smtp_not_configured` et `private_network_blocked` ont leur propre `code` (`409`) : `docs/NOTIFICATIONS.md` corrigé en conséquence.
- Formulaires en état local (comme les écrans de maintenance) avec les mêmes bornes que le serveur ; le serveur reste l'autorité (messages de validation affichés sous le formulaire).
- Hors périmètre, laissé tel quel : le journal e-mail hérité de 05c sur la page Administration > E-mail (`OutboxCard`).
- Le scénario E2E « notifications » démarre un récepteur HTTP local (127.0.0.1) : `BlockPrivateNetworks` doit rester à faux (défaut).

### Notes de réalisation (08b-1, modèles)

- Décisions D1 à D5 validées : modèle par défaut = mise en page actuelle (formulation dans `messages.*.json`, aucune duplication), deux types (`email`, `text`), le webhook et les monitors sans modèle, filtre `raw` interdit, bascule sur le modèle par défaut si un modèle échoue à l'envoi, pas de logo dans l'e-mail.
- Ajouts à l'isolation après essai : Fluid construit une plage `(1..100000000)` en entier (15 s, 10⁸ valeurs) et `append` en boucle double une chaîne jusqu'à épuiser la mémoire ; d'où le refus des plages, la borne du résultat des filtres et du message, et le retrait de `capture` et `liquid`.
- `NotificationRenderer` devient *scoped* (il lit les modèles du tenant). Le texte des messages par défaut est inchangé (`MessageTemplateTests.TheDefaultChatTemplate_WritesTheSameTextAsBefore`).
- L'éditeur (front) vient en 08b-3 ; seuls les libellés d'audit sont ajoutés au front.

### Notes de réalisation (08b-2, rapport et anomalies)

- Référence des anomalies recalculée à chaque run (20 derniers succès), pas de table de référence ; seules les anomalies sont gardées (`JobAnomaly`). Échelle bornée par un plancher (10 % de la médiane, 16 Mio, 60 s) pour qu'un historique très régulier ne donne pas de faux positif ; seuls les dépassements vers le haut comptent. Facteur réglable par tenant (2 à 20, défaut 5).
- Rapport : réglages par tenant (jour, heure, fuseau IANA ; défaut lundi 8 h `Europe/Paris`), envoyé par le balayage des conditions, une fois par créneau, rattrapé 24 h au plus. Il passe par les règles (`weeklyReport`, sans filtre) : les canaux sont ceux des règles, pas un e-mail imposé. Envoi immédiat possible (`POST /api/v1/notifications/report/send`).
- Deux nouveaux événements, `anomaly` et `weeklyReport`, avec leurs textes FR/EN et leurs modèles par défaut (W03). Détail des formats : `docs/NOTIFICATIONS.md`.
- Le front (réglages, liste des anomalies, section du tableau de bord) vient en 08b-3 ; seuls les libellés d'audit sont ajoutés.

### Notes de réalisation (08b-3, front)

- Décisions D1 à D4 validées : deux onglets ajoutés à `/notifications` (« Modèles », « Rapport et anomalies »), éditeur en `textarea` sans bibliothèque, aperçu HTML dans une `iframe sandbox` sans script, drapeau de volume du faux restic pour l'E2E. Aucune nouvelle dépendance.
- Code : `src/web/src/notifications/` (TemplatesTab, TemplateEditor, ReportTab, templatesApi, règles `anomaly` et `weeklyReport`), `src/web/src/anomalies/` (anomaliesApi, AnomalyList, JobAnomalies, AnomaliesCard, useAnomalyFormat), onglet « Anomalies » de `/jobs/:id`, carte du tableau de bord, `lib/useSettled`. La mutation d'enregistrement vit dans le composant parent : le formulaire est recréé à partir des valeurs enregistrées et le message de confirmation doit lui survivre.
- E2E : `fake-restic.sh` lit un fichier `added` (octets ajoutés par une sauvegarde, 20 Mio par défaut ; `setDataAdded`). Le scénario « templates, weekly report and anomalies » fait 5 sauvegardes normales puis une à 15 fois le volume : le webhook reçoit l'événement `anomaly`, puis le rapport envoyé tout de suite (`weeklyReport`, élément `report`).

## Critères d'acceptation

- [x] Chaque canal testé (tests d'intégration avec serveurs factices, ex. smtp4dev / serveur HTTP de test). Fait en 08a-2 : `NotificationTests` (serveur SMTP et récepteur HTTP factices).
- [x] Un échec suivi d'un succès produit exactement une alerte et une notification de reprise. Fait en 08a-3 : `NotificationTests.AFailure_IsReportedOnce_WithinTheCooldown_ThenOneRecovery_WithoutItsSecrets`.
- [x] Aucune donnée sensible dans les messages (tests sur le rendu). Fait en 08a-2 : `NotificationTextTests` et la charge webhook de `NotificationTests`.
- [x] Modèles personnalisés appliqués ; aucune balise ne permet d'accéder à autre chose que le modèle de données fourni. Fait en 08b-1 : `MessageTemplateTests` (e-mail et messages Discord/Slack personnalisés, valeurs échappées en HTML, membres hors modèle vides, balises, plages, `raw`, filtres inconnus et dépassements refusés).
- [x] Rapport hebdomadaire exact sur un jeu de données de test. Fait en 08b-2 : `ReportAndAnomalyTests.TheWeeklyReport_IsExact_OnATestDataSet` (et envoi unique au créneau par les règles), `NotificationSettingsTests` (créneaux, changement d'heure).
- [x] Anomalie détectée sur un scénario simulé (volume x 15), pas de faux positif sur un historique stable. Fait en 08b-2 : `AnomalyDetectorTests` et `ReportAndAnomalyTests.AVolumeFifteenTimesTheUsual_IsAnAnomaly_KeptAndNotified_AfterAStableHistoryWithout`.
