# Phase 05 : Planification, rétention, hooks, hors ligne et tableau de bord

## Objectif

Les sauvegardes tournent seules selon un planning, appliquent leur rétention, exécutent leurs hooks, continuent si le serveur est indisponible, et le tableau de bord donne une vision claire de l'état global.

## Périmètre

### Planification
- Expressions cron 5 champs avec fuseau IANA, parsées par **Cronos** côté serveur et agent.
- Le serveur envoie `SyncSchedule` (révision complète des jobs de l'agent) à chaque connexion et à chaque modification d'un job.
- L'agent persiste le planning localement et exécute les jobs **selon son horloge locale**, connecté ou non.
- Rattrapage : si l'agent était arrêté à l'heure prévue, exécution unique au démarrage si le dernier succès date de plus d'une période (comportement configurable par job : rattraper ou ignorer).
- UI : préréglages (« quotidien à HH:MM », « toutes les N heures », « hebdomadaire ») + mode cron avancé avec aperçu des 5 prochaines exécutions.

### Rétention
- Après un `backup` réussi : `restic forget --tag bh-job:<jobId> --keep-* ... --prune`.
- `prune` peut être coûteux : option par job « prune à chaque run » ou « prune hebdomadaire ».

### Hooks
- Exécution des hooks déclarés dans `agent.json`, référencés par nom dans le job.
- Timeout par hook, sortie capturée (tronquée) dans le log du run.
- Échec du pré-hook : run en échec, sauvegarde non lancée (comportement par défaut) ; option « continuer malgré l'échec ».
- Post-hook exécuté même si la sauvegarde échoue, avec la variable `BACKUPHUB_RUN_STATUS` transmise.

### Exécution hors ligne
- Cache local des secrets par job (voir ADR-0005) : DPAPI machine sous Windows, fichier chiffré `0600` sous Linux. Mis à jour à chaque `GetJobSecrets`.
- File persistante des `JobEvent` non transmis, rejouée dans l'ordre à la reconnexion.
- Serveur : statut `Lost` pour un run `Running` sans nouvelle depuis un délai configurable.

### Quotas et espace (F13)
- Commande `GetRepositoryStats` : `restic stats --mode raw-data` et `rclone about` sur la destination.
- Collecte périodique (défaut : quotidienne et après chaque `prune`), stockage dans `RepositoryStats`.
- UI : espace utilisé par dépôt et par destination, quota restant, tendance sur 30 jours, avertissement au-delà d'un seuil (défaut 85 %).

### Alertes e-mail par tâche (F36)
- Administration > E-mail : configuration SMTP (MailKit), mot de passe chiffré, envoi de test.
- Par job : cases « En cas d'échec » (défaut coché), « En cas de succès » (défaut décoché), « En cas de retard » (défaut coché), liste de destinataires.
- Retard : aucun succès dans le délai attendu (défaut 2 x la période du cron), détecté par le serveur même si l'agent est hors ligne.
- E-mail HTML + texte brut aux couleurs de la marque, FR/EN : statut, agent, job, durée, volume, erreur filtrée, lien vers l'exécution dans l'UI (`PublicUrl`).
- File d'envoi persistante avec reprises ; échecs d'envoi visibles dans l'UI.
- Ce mécanisme est généralisé en phase 08 (autres canaux, règles, modèles personnalisables) sans changer le comportement des cases par job.

### Tableau de bord et alertes visuelles
- Tableau de bord complet conforme à `docs/design/dashboard-reference.html` : KPI, santé, carte héros, À surveiller, espace, volume ajouté, prochaines exécutions, exécutions récentes (voir `UI.md`).
- Seuils configurables : « pas de succès depuis X heures » par job (défaut : 2 x la période du cron).

## Critères d'acceptation

- [x] Un job programmé toutes les 5 minutes s'exécute sans intervention, en heure locale correcte (test incluant un changement d'heure été/hiver en unitaire) (05a-2, `JobSchedulerTests.AJobEveryFiveMinutes_RunsAtEachOccurrence_WithoutIntervention`, `CronPlanTests` sur les bascules de `Europe/Paris`).
- [x] Serveur arrêté : l'agent exécute ses jobs programmés ; au redémarrage du serveur, l'historique complet apparaît sans doublon (05a-3, `AgentConnectionTests.ServerStopped_TheAgentRunsItsScheduledJobs_AndTheFullHistoryAppearsOnce_WhenTheServerIsBack` : vrai agent, faux restic, serveur redémarré sur la même base ; rejeu idempotent dans `RunTests.Events_AreRecordedOnce_EvenReplayed`).
- [x] Rétention appliquée : le nombre de snapshots respecte la politique (test avec `keep_last`) (05a-2, faux restic : arguments `forget --keep-last` et prune dans `BackupExecutorTests` et `RunCoordinatorTests`. Avec `--keep-within=7d` (S15), le compte `keep_last` ne s'applique qu'aux snapshots de plus de 7 jours ; vérification avec un vrai restic et Google Drive à faire à la main).
- [x] Hook pré inexistant dans `agent.json` refusé à l'enregistrement du job ; échec de pré-hook correctement reflété (05b, `HookTests.APreHook_NotDeclaredInAgentJson_IsRefusedWhenTheJobIsSaved` et suivants côté serveur, `RunCoordinatorTests` côté agent : pré-hook en échec, délai dépassé, nom non déclaré, option « continuer » ; `JobsPage.test.tsx` pour l'éditeur).
- [x] Modification d'un job reflétée sur l'agent en moins de 5 s s'il est connecté (05a-1, `ScheduleTests.AChange_ReachesTheConnectedAgent_InLessThanFiveSeconds`).
- [x] Tableau de bord exact sur un jeu de données de test (05c, `DashboardTests` côté serveur : jeu de données fixe, chaque chiffre vérifié ; `DashboardPage.test.tsx` côté interface : mêmes chiffres, badges d'évolution, « À surveiller »).
- [x] Espace utilisé et quota Google Drive affichés et cohérents avec la console Google (05b : `StorageTests` vérifie que les chiffres affichés sont exactement ceux lus par l'agent, `RepositoryStatsProbeTests` la lecture de `restic stats` et `rclone about`, `DestinationsPage.test.tsx` l'affichage. Comparaison avec la console Google à faire à la main avec un vrai compte : « Utilisé sur le compte » doit égaler l'espace de stockage de la console, Gmail et Photos compris).
- [x] E-mail reçu pour un échec, pour un succès quand la case est cochée, aucun quand elle ne l'est pas (05c, `AlertTests` avec un serveur SMTP factice local : échec, succès coché, aucun e-mail sans case ni destinataire, reprise des envois, SMTP non configuré).
- [x] Job programmé dont l'agent est éteint : e-mail de retard envoyé une seule fois, puis e-mail de reprise au succès suivant (05c, `AlertTests`, balayage de retard puis succès suivant ; aucune dépendance à l'agent).

## Découpage en sous-étapes

| Sous-étape | Contenu |
|---|---|
| 05a-1 | Planning côté serveur (cron 5 champs + fuseau IANA, rattrapage, rétention), `SyncSchedule` à la connexion et à chaque modification, UI de planification (préréglages, cron avancé, aperçu des 5 prochaines exécutions) |
| 05a-2 | Planning persistant de l'agent, exécution selon son horloge, rattrapage, rétention (`restic forget --tag bh-job:<jobId>` + `prune`) |
| 05a-3 | Exécution hors ligne : cache chiffré des secrets par job (ADR-0005), file persistante des `JobEvent` rejouée dans l'ordre sans doublon |
| 05b | Hooks, quotas et espace (F13) (une seule sous-étape, à la demande du propriétaire) |
| 05c | Alertes e-mail par tâche (F36), tableau de bord et alertes visuelles (une seule sous-étape, à la demande du propriétaire) |

Décisions du découpage :

- 05a est redécoupée en trois (règle des 3 fonctionnalités : serveur et UI, ordonnanceur de l'agent, exécution hors ligne).
- Bibliothèque cron : **Cronos** 0.13.0 (MIT, sans dépendance), serveur en 05a-1 et agent en 05a-2.

### Notes de la sous-étape 5a-1

- Le domaine expose un port `ICronSchedule` (validation, prochaine occurrence) ; l'adaptateur Cronos vit dans l'infrastructure. Exactement 5 champs (format standard), pas de secondes.
- Intervalle minimal de **5 minutes** entre deux exécutions, vérifié sur les occurrences d'une année à partir d'une date fixe ; une expression qui ne s'exécute jamais est refusée.
- Rattrapage activé par défaut ; `PruneMode` hebdomadaire par défaut (`prune` coûte cher sur Google Drive). Le mode de prune est porté par `RetentionPolicy` dans le contrat.
- Une exécution programmée qui tombe pendant un run du même job sera mise en file **une seule fois** par job (appliqué par l'agent en 05a-2).
- `SyncSchedule` porte toutes les `JobDefinition` actives et programmées de l'agent (sans secret) et la révision du planning ; le serveur l'envoie après `Welcome` si la révision annoncée dans `Hello` diffère, et après chaque création, modification ou suppression d'un job. Les demandes d'un même agent sont fusionnées et traitées hors de la requête HTTP.
- En 05a-1 l'agent valide et garde le planning **en mémoire** (accusé `Ack`, refus `ERROR_INVALID`) ; la persistance et l'exécution arrivent en 05a-2.
- L'aperçu des prochaines exécutions est calculé par le serveur (`POST /api/v1/schedules/preview`) pour que l'UI et l'ordonnanceur partagent la même règle, changements d'heure compris (tests unitaires sur les bascules été/hiver de `Europe/Paris`).

### Notes de la sous-étape 5a-2

- L'agent référence **Cronos** 0.13.0 (déjà retenu en 05a-1) ; la même règle de lecture que le serveur : exactement 5 champs, fuseau IANA lu sur la machine.
- Planning persistant : `schedule.bin` (le `SyncSchedule` reçu, protobuf) ; historique local : `job-state.json` (première réception, dernière réussite, dernier prune). Tous deux dans le dossier de données, propriétaire seul, écriture atomique. Un fichier illisible est ignoré.
- Ordonnanceur (`JobScheduler`) : réveil à la prochaine échéance, au plus tard une minute après, et à chaque nouveau planning ou fin de run. File d'une entrée par job, vidée dans l'ordre ; une échéance d'un autre job pendant un run attend aussi (décision 05a-2).
- Rattrapage au démarrage uniquement, une fois, si une échéance est tombée depuis la dernière réussite locale ou, à défaut, depuis la réception du job.
- Hors connexion avant 05a-3 : le run programmé est tenté et se termine en `FAILED` faute de secrets (décision 05a-2).
- Rétention : `restic forget --tag bh-job:<jobId> --group-by= --keep-*` après chaque backup réussi, `--prune` à chaque run ou une fois par semaine. **Conflit S15 tranché (option A)** : l'agent ajoute toujours `--keep-within=7d` tant que le déverrouillage de F26 (phase 07) n'existe pas. Un échec de rétention laisse le run réussi avec un avertissement (décision 05a-2).
- Correctif serveur : la fermeture du flux par l'agent pendant l'écriture d'un `SyncSchedule` annulait l'écriture et faisait finir l'appel en erreur (échec CI de la PR 33). La pompe laisse désormais finir l'écriture en cours (5 s au plus) ; un planning non accusé pour cause de déconnexion est journalisé comme hors ligne.

### Notes de la sous-étape 5a-3

- Aucun nouveau paquet : AES-GCM de la BCL, DPAPI par `System.Security.Cryptography.ProtectedData` déjà référencé par l'agent.
- Cache des secrets (`JobSecretCache`, `ISecretSealer`) : `job-secrets.bin` + `secrets.key` (Linux et macOS), DPAPI machine (Windows). Alimenté par chaque `GetJobSecrets` valide d'un job **du planning courant** (un run manuel d'un job non programmé ne laisse rien), utilisé seulement si le serveur est injoignable, purgé au retrait du job, sur refus du serveur et à la révocation reçue. Pas d'expiration (décision 05a-3).
- File des événements (`JobEventOutbox`, `JobEventStore`) : `job-events.bin`, 10 000 événements hors `PROGRESS`, ajout en fin de fichier à la publication, retrait regroupé (1 s). **Option A** (décision 05a-3) : les événements écrits dans les 5 dernières minutes sont renvoyés après une fin de flux qui n'est pas l'arrêt de l'agent ; le serveur, idempotent, n'en garde qu'un.
- Le critère d'acceptation est vérifié par le rattrapage au démarrage (05a-2) plutôt que par une horloge simulée : l'historique local est reculé de deux jours pendant que le serveur est arrêté.

### Notes de la sous-étape 5b

- **Une seule sous-étape** malgré la proposition de redécoupage (décision du propriétaire) : hooks (agent, serveur, éditeur) et espace (agent, serveur, interface).
- Seul nouveau paquet : **Recharts** 3.11.1 (MIT) dans le front, pour la tendance sur 30 jours (déjà prévu par `UI.md`).
- Hooks : nom validé par la même règle que l'agent (`\z` en fin d'expression : un nom suivi d'un saut de ligne est refusé). Variables `BACKUPHUB_JOB_ID`, `BACKUPHUB_RUN_ID`, `BACKUPHUB_RUN_STATUS` ; `PATH` fixe ; sortie de hook dans `error_message` bornée à 1 024 caractères (la limite du message de run côté serveur, pas 2 Kio comme envisagé dans le plan).
- Annulation : pendant le pré-hook, le hook est arrêté et le post-hook reçoit `cancelled` ; le post-hook n'est pas interrompu par l'annulation du run (décision 05b).
- Espace : `stored_bytes` vient de `restic stats --mode raw-data` (ce que le dépôt occupe réellement, après compression et déduplication). Le quota vient de `rclone about` et couvre **tout le compte Google** : l'interface distingue « Utilisé par les sauvegardes » et « Utilisé sur le compte » (décision 05b).
- Mesure après un prune (`RunSummary.pruned`, nouveau champ) et une fois par jour ; pas de mesure à la création du dépôt (la passe quotidienne s'en charge). Le seuil d'avertissement est une option du serveur (`BackupHub:Storage:QuotaWarningPercent`) en attendant un écran de réglages (décision 05b).

### Notes de la sous-étape 5c

- **Une seule sous-étape** malgré la proposition de redécoupage (05c-1 alertes, 05c-2 tableau de bord), à la demande du propriétaire.
- Nouveaux paquets (accord du propriétaire) : **MailKit** 4.18.2 (MIT, envoi SMTP) et **Fluid.Core** 2.41.2 (MIT, modèles Liquid sans exécution de code), côté infrastructure uniquement.
- **Serveur SMTP** : réglage par tenant (Administration > E-mail), mot de passe chiffré au repos (`ITenantDataProtector`, finalité `smtp-password`), jamais renvoyé par l'API ; modification et test audités (`EmailSettingsUpdated`, `EmailTestSent`). Le serveur contacte l'hôte défini par l'administrateur, avec des délais bornés (`BackupHub:Alerts:SmtpTimeout`, 20 s) et sans secret dans les messages d'erreur.
- **File d'envoi** : table `MailMessages`, clé d'idempotence unique (`run:{id}:failed|succeeded|recovered`, `late:{jobId}:{ticks}`), reprises espacées (1 min, 5 min, 30 min, 2 h, 6 h), échec définitif sur refus permanent. Sans SMTP configuré, le message est abandonné avec le motif `smtp_not_configured` (pas d'accumulation). Historique gardé 30 jours.
- **Événements déclencheurs** : seuls les runs `Succeeded` et `Failed` envoient (pas `Lost`, ni `Cancelled`). Par job : échec (activé par défaut), succès (désactivé), retard (activé), destinataires (10 au plus), délai de retard en heures (1 à 8 760) ; sans destinataire, rien n'est envoyé.
- **Retard** : détecté **par le serveur seul** (horloge et historique du serveur, indépendant de l'agent, donc valable agent éteint). Un job activé et planifié est en retard après `lateAfterHours`, à défaut après `lateFactor` fois (2 par défaut) la période entre deux occurrences du cron, comptés depuis le dernier succès ou, sans succès, depuis la création du job. Un job désactivé ou sans planning n'est jamais en retard. Un seul e-mail de retard par période de retard (`LateNotifiedAt`) ; le succès suivant l'efface et envoie l'e-mail de **reprise**, **qui remplace** l'e-mail de succès ordinaire. La reprise n'est envoyée que si un e-mail de retard l'a précédée.
- **Modèles** : Liquid (Fluid), HTML et texte brut, dans la langue par défaut de la marque (fr, en), nom et couleur d'accent de la marque (`IBrandProvider`), lien `BackupHub:PublicUrl/runs?job=…&run=…` (la page Exécutions ouvre le détail avec `?run=`). Le serveur tourne en mode globalisation invariante : les dates et nombres des e-mails sont formatés à la main (UTC, virgule décimale en français).
- **Seuils** : par tenant (Paramètres > Seuils d'alerte, lecture pour tous, modification par les administrateurs, audité `AlertThresholdsUpdated`) : avertissement de quota (50 à 99 %, défaut `BackupHub:Storage:QuotaWarningPercent`) et facteur de retard (1 à 20, défaut 2).
- **Tableau de bord** : `GET /api/v1/dashboard` rend tout en une réponse (KPI avec valeurs précédentes pour les badges, santé 7 jours, à surveiller classé du plus grave au moins grave, espace par destination et par agent, volume ajouté sur 14 jours UTC, prochaines exécutions par heure UTC sur 7 jours et 8 prochaines). Les exécutions récentes viennent de la liste des runs. L'interface se rafraîchit aux événements SSE `run` et `agent`, et chaque minute (un retard n'a pas d'événement).
- **Reporté** : la pastille « Bases de données » et la légende Fichiers / Bases de la maquette attendent la phase 06 ; la grille heures x jours est réduite à une bande de jours avec pastilles d'intensité et à la liste des prochaines exécutions.
- Vérification à faire à la main : un envoi réel vers un fournisseur SMTP (STARTTLS) et le rendu de l'e-mail dans un vrai client de messagerie.
