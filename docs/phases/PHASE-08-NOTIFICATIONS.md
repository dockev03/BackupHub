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

## Critères d'acceptation

- [ ] Chaque canal testé (tests d'intégration avec serveurs factices, ex. smtp4dev / serveur HTTP de test).
- [ ] Un échec suivi d'un succès produit exactement une alerte et une notification de reprise.
- [ ] Aucune donnée sensible dans les messages (tests sur le rendu).
- [ ] Modèles personnalisés appliqués ; aucune balise ne permet d'accéder à autre chose que le modèle de données fourni.
- [ ] Rapport hebdomadaire exact sur un jeu de données de test.
- [ ] Anomalie détectée sur un scénario simulé (volume x 15), pas de faux positif sur un historique stable.
