# Interface utilisateur

## Direction visuelle

Style **bento clair et chaleureux** : grandes cartes blanches très arrondies sur fond gris perle, une couleur d'accent orange franche, une carte « héros » pleine couleur, des chiffres larges et des animations douces. Le système complet (tokens, composants, animations) est dans **`docs/DESIGN-SYSTEM.md`** et la maquette de référence exécutable dans **`docs/design/dashboard-reference.html`** (à ouvrir dans un navigateur).

- **Thème clair par défaut**, thème sombre complet, bascule dans l'en-tête, suit le système au premier lancement.
- Accent issu de la marque (défaut orange `#F26A2E`). Couleurs d'état réservées aux statuts.
- Typographie : Plus Jakarta Sans pour l'interface, JetBrains Mono pour chemins, tailles, durées, identifiants.
- Composants : **shadcn/ui** restylé selon les tokens, icônes **lucide-react**, graphiques **Recharts**, animations **framer-motion**.
- Responsive : bento sur 12 colonnes, 6 sous 1100 px, une colonne sous 720 px.
- Accessibilité : contrastes AA, navigation clavier, libellés ARIA, `prefers-reduced-motion` respecté.

## Structure

- **Barre supérieure** (pas de barre latérale) : logo de marque dans une pastille à gauche, **navigation en pilule centrée** (élément actif en pilule sombre), à droite bascule clair/sombre, notifications, paramètres, avatar.
- Sous la barre : à gauche le champ **« Rechercher... » en grand** (décoratif en v1 : ni recherche ni palette de commandes Ctrl+K ne sont encore réalisées), à droite les **KPI** en gros chiffres avec badge d'évolution.
- Contenu en **grille bento** de cartes.
- Sur mobile : navigation dans un menu déroulant depuis le logo, KPI sur deux lignes.

## Pages

### Connexion
1. Identifiant + mot de passe.
2. Code TOTP (ou passkey si configurée : bouton « Utiliser une passkey », 10c-1), option « utiliser un code de récupération ».
3. Premier login sans 2FA : écran obligatoire d'enrôlement TOTP (QR code + clé manuelle + vérification d'un code + affichage unique des codes de récupération).

### Tableau de bord
Disposition de référence : `docs/design/dashboard-reference.html`.
- KPI en tête : agents en ligne / total, sauvegardes 24 h, échecs 24 h, volume protégé, avec badges d'évolution.
- **Santé des sauvegardes** : taux de réussite 7 jours, jauge semi-circulaire, pastilles par plateforme (Linux, Windows, bases) avec compteurs, dernier échec en toast.
- **Carte héros orange « Sauvegardes en cours »** : nombre de jobs actifs, bouton « Lancer un job ».
- **À surveiller** : cartes empilées (jobs en retard ou en échec, agents hors ligne, certificats, quotas), qui se déploient au survol.
- **Espace de la destination** : anneau de remplissage, répartition par agent.
- **Volume ajouté** : histogramme hachuré sur 14 jours, barre du jour pleine en orange avec infobulle.
- **Prochaines exécutions** : bandeau de jours en pilules, grille heures x jours en pastilles dont l'intensité reflète le volume attendu, popover sombre sur la prochaine exécution, légende Fichiers / Bases.
- **Exécutions récentes** : tableau avec statuts en pilules, progression des runs en cours en temps réel.
- Réalisation 05c : une seule réponse `GET /api/v1/dashboard` plus la liste des runs. Réalisation 06e : la pastille Bases (instances en ligne sur total, lien vers la page Bases) ; la légende Fichiers / Bases des prochaines exécutions reste à faire.

### Agents
- Tableau : nom (et nom d'hôte s'il diffère), statut (en ligne / hors ligne / révoqué, temps réel par SSE), système, version agent, dernière activité relative, groupes et étiquettes. Le nombre de jobs et le dernier run n'y figurent pas en v1. Filtres (recherche, statut, groupe, étiquette) conservés dans l'URL.
- Bouton « Ajouter un agent » (administrateurs) : assistant en deux temps. Formulaire (libellé du jeton, adresse du serveur préremplie depuis l'URL publique, dossiers à sauvegarder), puis jeton affiché **une seule fois** avec la commande de la plateforme (onglets Linux et Windows) et un bouton de copie. Linux : archive extraite, jeton sur l'entrée standard de `install.sh --token-stdin` (`printf` est un builtin, le jeton n'apparaît pas dans la liste des processus). Windows : commande `msiexec` silencieuse avec `SERVER_URL`, `CA_FINGERPRINT`, `ALLOWED_ROOTS` et `ENROLL_TOKEN` (propriété cachée), à lancer dans une invite de commandes administrateur (09c). `<archive>` désigne le nom de l'archive sans extension (il dépend de la marque et de la version). L'assistant attend l'enrôlement (jeton consommé) puis affiche l'agent en ligne.
- Bouton « Groupes et étiquettes » (administrateurs) : création, renommage, couleur, suppression avec confirmation.
- Détail d'un agent (`/agents/:id`) : informations système, versions restic et rclone, certificat (expiration, série, empreinte), racines autorisées et hooks disponibles (lecture seule, définis localement), groupes et étiquettes (cases à cocher pour les administrateurs), actions (renommer, révoquer avec confirmation). Les disques ne sont pas affichés (le heartbeat n'est pas stocké) ; les jobs et l'historique de l'agent se consultent dans les pages Jobs et Exécutions.

### Navigateur de fichiers (onglet du détail agent)
- Arborescence à gauche (chargement paresseux par niveau), contenu du dossier à droite : nom, type, taille, date.
- Fil d'Ariane depuis les racines, chargement de la page suivante au défilement (liste fenêtrée : seules les lignes visibles sont dessinées, un dossier de plus de 10 000 entrées reste fluide), message « hors des racines autorisées » (avec retour aux racines) quand l'agent refuse un chemin. États vide, chargement, erreur, hors ligne, délai dépassé et occupé selon le champ `code` des réponses ; entrées illisibles affichées, grisées et non sélectionnables.
- Sélection multiple de dossiers/fichiers, conservée entre dossiers et entre onglets, dans le panneau « Sélection » (composant isolé, réutilisé par l'éditeur de jobs). Un dossier sélectionné comprend tout son contenu. Action « Créer un job avec cette sélection ». « Ajouter à un job existant » n'est pas réalisé en v1.
- Rappel visible : métadonnées uniquement, aucun contenu de fichier n'est lu.

### Jobs
- Liste (04e) : nom, agent, destination, sources, limite d'envoi en clair (« 2 Mio/s de 08:00 à 19:00 (Jours ouvrés) »), dernier statut, progression en direct d'un run en cours, activé. Planification en clair et prochaine exécution (05a-1).
- Éditeur (04e) : nom, agent et destination (choisis à la création, ensuite fixes), sources (un chemin absolu par ligne, ou « Créer un job avec cette sélection » depuis l'onglet Fichiers de l'agent), exclusions, activation, **limite d'envoi** (limite par défaut, plages horaires avec jours « Jours ouvrés », « Week-end », « Tous les jours » ou jour par jour, fuseau). Phase 05 : planification (préréglages + cron avancé avec aperçu des 5 prochaines exécutions), rétention, hooks (liste déroulante limitée aux hooks de l'agent).
- Création : le mot de passe du dépôt est affiché une seule fois quand le job crée le dépôt.
- Alertes e-mail (05c) : échec, succès, retard (cases), destinataires (un par ligne, 10 au plus), délai de retard en heures (vide : deux fois la période).
- Actions : exécuter maintenant, modifier, supprimer (04e). Activer ou désactiver un job se fait dans l'éditeur ; la duplication n'est pas réalisée en v1 (voir les modèles de jobs, F40).

### Exécutions
- Historique (04e) du plus récent au plus ancien, filtrable par agent et par job (dans l'adresse), « Charger plus ». Filtre par statut et période : à venir avec l'API.
- Progression en temps réel des runs en cours (barre, octets, fichiers, temps restant) par l'événement SSE `run` ; bouton « Annuler » (administrateurs).
- Détail : chronologie, statistiques Restic, snapshot, message de l'agent (avertissement ou erreur). Aucun extrait de log n'est stocké en v1.

### Destinations
- Liste de cartes (nom, statut, dossier racine, client OAuth) et création guidée d'une destination Google Drive en deux étapes : client OAuth et dossier racine, puis autorisation. Actions (administrateurs) : tester (choix d'un agent en ligne, résultat selon les codes stables de l'API), autoriser ou ré-autoriser, renommer, supprimer avec confirmation. Le flux intégré n'est proposé que si `GET /api/v1/destinations/oauth/availability` répond `available` ; sinon (`public_url_missing`, `not_https`, `host_is_ip`) l'interface guide le repli `rclone authorize` (client OAuth « Application de bureau »). Après le flux, le navigateur revient sur `/destinations?oauth=ok|<code>&id=<destination>`.
- Dépôts associés par agent, avec action « Révéler le mot de passe du dépôt » (réauthentification 2FA requise, auditée).

### Bases de données (06e)
- Page `/databases` (entrée « Bases » de la barre) : cartes des instances de tous les agents (moteur, accès, origine des identifiants, dernière restauration), création et modification en dialogue (accès conteneur découvert, local, distant ou fichier SQLite ; mot de passe en écriture seule), suppression avec confirmation, puis « Restaurations récentes » avec annulation d'une restauration en cours.
- Dialogue de restauration : nouvelle base par défaut ; écrasement sur choix explicite, avec avertissement, nom retapé et code TOTP ; Redis et SQLite renvoient vers la procédure manuelle (`DATABASES.md`).
- Onglet « Docker » du détail agent : conteneurs de bases et projets Compose découverts, « Sauvegarder cette base » et « Sauvegarder ce projet ».

### Audit
- Journal filtrable. L'export CSV n'est pas réalisé en v1.

### Paramètres
- Profil, mot de passe, 2FA (TOTP, passkeys, codes de récupération). Carte « Passkeys » (10c-1) : liste, ajout (nom + code TOTP), renommage, suppression (code TOTP) ; message explicatif quand l'adresse ne permet pas les passkeys (IP, HTTP).
- Utilisateurs et rôles (Admin, 10c-2) : page `/admin/users` (lien « Utilisateurs et rôles » des paramètres) listant les comptes (nom, identifiant, rôle, état actif, en attente d'activation ou désactivé, dernière connexion) ; « Inviter un utilisateur » (identifiant, nom affiché, rôle, code TOTP) affiche une fois le lien d'activation à transmettre ; par compte, sauf le sien : changer le rôle, désactiver ou réactiver, réinitialiser la 2FA (nouveau lien), nouveau lien pour un compte en attente. Chaque action redemande le code TOTP.
- Page publique `/activate#<jeton>` : nom du compte, choix et confirmation du mot de passe, puis enrôlement 2FA obligatoire. Un lien invalide renvoie vers la connexion.
- Ré-authentification (10c-2) : un seul champ « Code de l'application d'authentification » (`ReauthCodeField`) dans tous les dialogues d'action critique, dont la révocation d'un agent et la suppression d'une destination.
- Paramètres globaux : fuseau par défaut, seuils d'alerte (05c : avertissement de quota, facteur de retard).
- Administration > E-mail (05c) : serveur SMTP (mot de passe jamais réaffiché), message de test, derniers envois et leurs erreurs.

## Pages et écrans ajoutés par les fonctionnalités retenues

- **Assistant de premier démarrage** (W06) : parcours en étapes, voir `WHITE-LABEL.md`.
- **Agents** : groupes et étiquettes (F44), filtres par groupe ; onglet « Docker » listant conteneurs de bases et projets Compose découverts (F02), avec « Sauvegarder cette base ».
- **Éditeur de job, section « Alertes e-mail »** (F36) : cases « En cas d'échec » (cochée par défaut), « En cas de succès » (décochée), « En cas de retard » (cochée : aucune sauvegarde réussie dans le délai attendu), destinataires (défaut : e-mail de l'administrateur). L'e-mail de test s'envoie depuis Administration > E-mail.
- **Administration > E-mail** : serveur SMTP, port, chiffrement, identifiants, expéditeur, test d'envoi.
- **Assistant « Ajouter un agent »** : choix de la plateforme (Linux ou Windows en v1.0) ; commande d'installation prête à copier. Prévu ensuite : macOS (phase 11), **QR code** pour les mobiles (URL, jeton, empreinte CA) et lien de téléchargement de l'APK (phases 12 et 13).
- **Agents** : icône de plateforme. Prévu (phases 12 et 13) pour les mobiles : dernière synchronisation, batterie et réseau, préférences locales affichées en lecture seule, pas d'onglet Fichiers.
- Bandeau d'avertissement permanent si l'interface est servie en HTTP pur.
- **Éditeur de job** : sources typées (Fichiers, Base de données, Projet Compose, 06e), option de cohérence Docker (F04, 06e), limite de bande passante avec plages horaires (F12), création depuis un modèle (F40).
- **Snapshots** (détail d'un job) : liste chronologique, navigation dans un snapshot, comparaison de deux snapshots avec vue ajouts / modifications / suppressions (F24), restauration de fichiers vers le même agent ou un autre (F21, F25), restauration de base vers une cible (F22). Réalisation 07a-3 : page `/jobs/:id` (nom du job dans la liste des jobs) avec deux onglets. « Snapshots » : liste du plus récent au plus ancien, filtrée par contenu (tous, fichiers, bases, projets Compose), deux cases à cocher pour comparer (statistiques puis chemins groupés par type de changement), « Parcourir » (même liste fenêtrée et même panneau « Sélection » que le navigateur de fichiers, arbre toujours écrit en `/`) et, pour les administrateurs, « Tout restaurer » ou « Restaurer la sélection ». Le dialogue de restauration ne demande aucun dossier (l'agent crée un sous-dossier daté de son `restoreDirectory`) ; « Un autre agent » propose les agents actifs du tenant hors celui du job, avec avertissement et code TOTP (effacé après un refus). Suivi du statut, du dossier écrit et des compteurs, annulation tant que la restauration tourne. « Restaurations » : historique des restaurations de fichiers du job, annulation pour les administrateurs. Les messages d'erreur suivent le `code` de l'API (agent hors ligne, occupé, délai, agent trop ancien, restauration désactivée, code incorrect, compte verrouillé...), avec le message de l'agent pour `agent_error`. Le dialogue de restauration de base choisit son snapshot dans une liste (snapshots de la base dans le dépôt du job, le plus récent par défaut) au lieu d'un identifiant saisi.
- **Intégrité** (07b-4) : page `/integrity` (entrée « Intégrité » de la barre), une carte par dépôt : santé (sain, endommagé, contrôle impossible, jamais contrôlé), dernier et prochain contrôle, planification en clair. Un dépôt endommagé affiche les fichiers de données cassés et les messages de restic. Administrateurs : « Contrôler maintenant », annulation tant que le contrôle tourne, réglages (actif, intervalle de 1 à 90 jours, part relue de 0 à 100 %, contrôle complet mensuel). Historique des contrôles repliable.
- **Tests de restauration** (07b-4) : onglet du détail d'un job (`/jobs/:id?tab=tests`) : réglages (actif, intervalle, nombre de fichiers), prochain test, « Lancer un test maintenant », historique avec le verdict, le résultat de chaque fichier (identique, vérifié, différent, absent) et le rapport JSON téléchargeable (F23).
- **Suppressions** (07b-4) : onglet du détail d'un job (`?tab=deletions`) : demandes avec leur date d'envoi à l'agent et « Annuler la demande » pendant le délai de grâce ; « Demander une suppression » ouvre un dialogue (snapshots à cocher, ceux de moins de l'âge minimal grisés, avertissement, code TOTP effacé après un refus) (F26).
- **Paramètres > Protection contre la suppression** (07b-4) : âge minimal et délai de grâce, avertissement « Google Drive n'est pas un stockage immuable », avertissement de déverrouillage sous les défauts, code TOTP exigé pour tout changement.
- **Destinations** : espace utilisé et quota, tendance (F13).
- **Notifications** (08a-4) : page `/notifications`, ouverte par la cloche de la barre supérieure et par Paramètres, réservée aux administrateurs. Trois onglets. « Canaux » : une carte par canal (type, hôte de l'URL sans le chemin, jeton enregistré ou non, nombre de règles), « Envoyer un test » avec le résultat dans la carte (les erreurs suivent le code de l'API : aucun destinataire, SMTP absent, réseau privé bloqué, délai, redirection refusée, HTTP NNN), création et modification dans un dialogue propre à chaque type (destinataires pour l'e-mail, identifiant du chat et jeton du bot pour Telegram, jeton facultatif pour ntfy). L'URL et les jetons ne s'affichent jamais : un champ vide les conserve, « Retirer le jeton » les efface. Le canal e-mail par défaut ne se supprime pas, un canal utilisé par une règle non plus (message `channel_in_use`). « Règles » : événement, canal, ce qui est surveillé (agents, groupes, jobs ; vide = tout), seuil de l'événement (hors ligne, certificat, quota), délai minimal, regroupement et reprise ; un canal monitor (Uptime Kuma, Healthchecks) restreint la règle à un résultat de run et à un seul job, sans anti-rafale. Les règles des alertes d'un job (F36) sont en lecture seule avec un lien vers le job. « Journal d'envoi » : tableau des messages (date, événement, canal, sujets, statut, essais, code court de la dernière erreur), « Actualiser » et « Afficher plus » par pages de 50. Réalisation 08b-3 : deux onglets de plus. « Modèles » : langue et type de canal (e-mail, ou message pour Discord, Slack, Telegram et ntfy) au choix, la liste des événements marque les modèles modifiés ; l'éditeur propose objet, HTML et texte brut pour un e-mail, un seul texte pour un message (polices à chasse fixe, sans bibliothèque d'édition), les variables du modèle à insérer au curseur, « Recopier le modèle par défaut » (sans enregistrer) et « Réinitialiser » avec confirmation. L'aperçu est rendu par le serveur sur des données d'exemple après une courte pause de saisie ; le HTML est affiché dans une `iframe` sans aucun droit (`sandbox` vide, pas de script) et une source invalide affiche l'erreur du serveur, position comprise, sous le champ concerné. Le webhook, Uptime Kuma et Healthchecks n'ont pas de modèle (rappel affiché). « Rapport et anomalies » : jour, heure et fuseau du rapport hebdomadaire, facteur d'anomalie (2 à 20), dernier et prochain envoi, « Envoyer le rapport maintenant » (sans règle `weeklyReport` active, le message renvoie vers l'onglet Règles). Le formulaire de règle propose les événements « Anomalie de sauvegarde » et « Rapport hebdomadaire » ; ce dernier n'a pas de filtre.
- **Tableau de bord** : section « Anomalies » (F35, 08b-3) : les 5 plus récentes (job, mesure, valeur et valeur habituelle, écart en « N fois l'habitude », date), chacune menant à l'onglet « Anomalies » de son job ; message d'état vide quand rien n'est inhabituel.
- **Détail d'un job, onglet « Anomalies »** (08b-3, `/jobs/:id?tab=anomalies`) : les anomalies du job (volume ajouté ou durée dépassant nettement l'habitude), lisibles par tout utilisateur connecté.
- **Administration > Marque** : nom, logos, couleurs avec aperçu en direct, liens, pied de page (W01, W02).
- **Administration > Modèles de jobs** (10a-3, `/admin/templates`) : modèles fournis (lecture seule, « Dupliquer ») et propres au tenant, création, modification, suppression, « Appliquer » à des agents ou à un groupe (valeurs des paramètres, refus tout ou rien listé par agent, mots de passe de dépôt affichés une seule fois) ; « Créer depuis un modèle » sur la page Jobs.
- **Administration > Configuration** (10a-3, `/admin/configuration`) : export chiffré par phrase de passe, avec ou sans secrets (code TOTP avec les secrets) ; import en trois temps (fichier, phrase de passe et mode fusion ou remplacement ; aperçu des différences avec correspondance des agents ; confirmation par code TOTP et empreinte de l'aperçu) (F45).
- **Administration > Mises à jour agents** : versions disponibles, déploiement par agent ou groupe, état (F41). Réalisé en 10b-3 : `/admin/updates`, trois onglets (Déploiements avec détail par vagues, Paquets, Historique) et dialogue de déploiement avec code de l'application d'authentification.
- Sélecteur de langue FR/EN dans le profil (F46).

## Règles d'implémentation

- Toutes les données serveur via TanStack Query (cache, invalidation, états de chargement/erreur homogènes).
- Formulaires : état local React, sans bibliothèque de formulaires ; mêmes bornes de validation que le serveur.
- Formatage des tailles (Kio/Mio/Gio), durées et dates relatives centralisé dans un module utilitaire.
- Aucun secret affiché par défaut ; tout affichage de secret est une action explicite, temporaire, auditée.
- Aucun texte en dur : clés i18n uniquement. Aucun nom de marque en dur : `useBrand()`. Aucune couleur en dur : variables CSS des tokens.
