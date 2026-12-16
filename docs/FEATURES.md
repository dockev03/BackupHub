# Catalogue des fonctionnalités

Arbitrage du 2026-12-07. Les identifiants sont repris dans les spécifications de phase et les commits (`feat(F01): ...`).

Statut : **Retenu** = phases 00 à 10 dans la v1.0, phases 11 à 13 (macOS, Android, iOS) après la v1.0 et pas encore développées. **Plus tard** = non planifié, mais l'architecture ne doit pas l'empêcher.

## Retenues

| ID | Fonctionnalité | Phase |
|---|---|---|
| W01 | Configuration de marque (nom, logo, favicon, textes légaux) | 00 (socle), 01 (UI) |
| W02 | Thème par design tokens | 00 |
| F46 | Internationalisation FR/EN | 00 |
| W06 | Assistant de premier démarrage | 01 |
| NET1 | Interface accessible directement sur `http(s)://IP:port`, reverse proxy optionnel | 01 |
| W04 | Agent rebrandable | 02 |
| W05 | Images et binaires amd64 / arm64 | 02 (agent), 10 (release) |
| F44 | Groupes d'agents et étiquettes | 02 |
| F12 | Limitation de bande passante | 04 |
| F13 | Suivi du quota et de l'espace utilisé | 05 |
| F36 | Alerte e-mail par tâche : échec, succès, retard (cases à cocher par job) | 05 |
| F01 | Bases MySQL / MariaDB / PostgreSQL | 06 |
| F02 | Découverte automatique des conteneurs de bases | 06 |
| F22 | Restauration d'une base vers une base cible | 06 |
| F03 | MongoDB, Redis, SQLite (SQL Server reporté, voir « Plus tard ») | 06 (fin de phase) |
| F04 | Mode cohérence Docker (arrêt temporaire de stack) | 06 |
| F05 | Sauvegarde de la configuration des stacks | 06 |
| F20 | Vérification d'intégrité planifiée | 07 |
| F21 | Restauration de fichiers unitaires | 07 |
| F24 | Comparaison entre deux snapshots | 07 |
| F25 | Restauration vers un autre agent | 07 |
| F26 | Protection contre la suppression | 07 |
| F23 | Test de restauration automatique | 07 |
| F30 | Notifications (SMTP, webhook, Discord, Slack, Telegram, ntfy) | 08 |
| F31 | Intégration Uptime Kuma push et Healthchecks | 08 |
| F33 | Rapport hebdomadaire par e-mail | 08 |
| F35 | Détection d'anomalies | 08 |
| W03 | Modèles d'e-mails et notifications personnalisables | 08 |
| WIN | Client Windows (barre des tâches) + installeur MSI | 09 |
| MAC | Agent macOS + client de barre de menus + `.pkg` | 11 (après la v1.0) |
| AND | Application Android (APK hors store) | 12 (après la v1.0) |
| IOS | Application iOS (hors App Store) | 13 (après la v1.0) |
| F40 | Modèles de jobs réutilisables | 10 |
| F41 | Mise à jour des agents depuis l'UI | 10 |
| F45 | Export/import de la configuration | 10 |

## Plus tard

| ID | Fonctionnalité | Contrainte sur la v1 |
|---|---|---|
| F10 | Destinations supplémentaires via rclone | `Destination.Type` extensible, aucune logique spécifique Google Drive hors de l'adaptateur de destination |
| F11 | Copie vers une seconde destination | Un job référence une destination ; prévoir qu'il puisse en référencer plusieurs sans casser le schéma |
| F32 | Intégration Home Assistant | Couvert partiellement par F30 (webhook) |
| F34 | Métriques Prometheus | Aucune |
| F42 | API publique documentée | API REST interne propre et versionnée (`/api/v1`) dès le départ |
| F43 | Authentification OIDC | Ne pas coupler l'autorisation au seul schéma Identity local |
| F50 à F52 | Multi-tenant | Modèle de données préparé en v1 (ADR-0014, sous-étape 1e) : `TenantId`, isolation, tenant unique. Gestion des tenants, inscription et marque par tenant plus tard |
| F03b | SQL Server | Décision du 2026-12-11 : pas de dump en flux possible (`BACKUP DATABASE` vers un fichier temporaire). Le type de moteur reste une énumération extensible |
| STORE | Publication sur les stores | Hors périmètre : distribution directe uniquement |

## Décisions structurantes

| Sujet | Décision | Référence |
|---|---|---|
| Modèle marque blanche | Une instance = un propriétaire, marque configurable | ADR-0009 |
| Multi-tenant | Préparé dans le modèle de données, non exposé en v1 | ADR-0014 |
| Licence | MIT | ADR-0009, `LICENSE` |
| Nom du produit par défaut | BackupHub | `branding/default/brand.json` |
