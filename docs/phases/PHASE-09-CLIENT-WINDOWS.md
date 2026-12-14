# Phase 09 : Client Windows de barre des tâches et MSI

Référence détaillée : `docs/WINDOWS-CLIENT.md`.

## Objectif

Offrir sous Windows 11 une installation en un MSI et une icône de barre des tâches qui donne l'état des sauvegardes de la machine.

## Périmètre

- Projet `BackupHub.Agent.Ipc` : contrat JSON versionné du named pipe.
- Serveur de pipe dans le service agent : ACL, identification de l'appelant, requêtes `GetStatus`, `SubscribeEvents`, `RunJobNow`, `GetLogPath`.
- Projet `BackupHub.Tray` en **Avalonia** (réutilisé tel quel pour macOS en phase 11, transport IPC abstrait) : icône d'état, infobulle, menu, fenêtre d'état, toasts, thème clair/sombre, FR/EN, marque de construction.
- Déclencheur `LocalTray` remonté au serveur et audité.
- Installeur WiX : service + tray + `restic` + `rclone`, propriétés `SERVER_URL` et `ENROLL_TOKEN` (caché), mises à niveau majeures, désinstallation propre.
- Étape de signature Authenticode dans le pipeline (activée si un certificat est fourni).
- Mise à jour de l'assistant « Ajouter un agent » : commande `msiexec` prête à copier.

## Critères d'acceptation

- [ ] Installation silencieuse : agent enrôlé et en ligne, icône visible à l'ouverture de session.
- [ ] `ENROLL_TOKEN` absent des journaux MSI (`/l*v`).
- [ ] États de l'icône corrects pour : succès, en cours, échec, serveur injoignable, service arrêté.
- [x] Utilisateur standard : `GetStatus` autorisé ; `RunJobNow` refusé si `allowRunNow = admins` (`LocalIpcServerTests`, 09a).
- [x] Aucune requête locale ne peut arrêter, mettre en pause ou quitter l'agent, ni désactiver un job (`IpcContractTests`, 09a).
- [ ] Mise à niveau du MSI : identité de l'agent conservée, pas de ré-enrôlement.
- [ ] Désinstallation : service supprimé, données conservées ou supprimées selon le choix.
- [ ] Un build avec une marque de test produit un MSI, un service et un tray à cette marque.

## Découpage

09a (contrat IPC, serveur de pipe, `LocalTray`), 09b-1 (client Avalonia : projet, transport abstrait, icône, menu), 09b-2 (fenêtre d'état, toasts, thème, FR/EN, marque), 09c (WiX, signature, assistant, `v0.9.0`). La sous-étape 09b d'origine (L) est redécoupée pour respecter les trois fonctionnalités au plus.

## Notes 09a

- **Jeu fermé de cinq requêtes** : `GetStatus`, `SubscribeEvents`, `RunJobNow`, `CancelRun`, `GetLogPath` (ajout de `CancelRun`, demandé : on peut arrêter une sauvegarde en cours depuis l'icône, jamais l'agent ni le client). La pause d'une sauvegarde n'existe pas : restic ne sait pas se suspendre, seule l'annulation est offerte.
- `CancelRun` ne touche que les sauvegardes (`RunCoordinator.TryCancelBackup`) : une restauration ou une opération de maintenance occupe le même créneau mais n'est pas annulable depuis le client. Même règle d'autorisation que `RunJobNow` (`tray.allowRunNow`).
- Déclencheur `LOCAL_TRAY` (proto 8) : l'agent démarre le run lui-même et le serveur le crée à `STARTED`, comme un run planifié. Audit serveur `LocalRunStarted`, écrit une seule fois (événement idempotent). L'annulation locale n'est pas auditée côté serveur (journal de l'agent seulement) : à décider si besoin (champ de `JobEvent`).
- Identité de l'appelant : jeton du client lu après sa première lecture (exigence de `ImpersonateNamedPipeClient`), « administrateur » = membre du groupe Administrateurs, jeton UAC filtré compris. Le PID du client n'est pas utilisé (écart assumé avec `GetNamedPipeClientProcessId` de la spécification : le jeton fait foi, un PID peut être réattribué).
- Écart : `tray.logPath` (optionnel) est ajouté à `agent.json` pour `GetLogPath` : l'agent n'écrit aucun fichier de journal lui-même (JSON sur la console, journal des événements Windows en service). À trancher en 09c avec l'installeur.
- Le dernier résultat d'un job (`lastOutcome`) vit en mémoire : après un redémarrage de l'agent il est inconnu jusqu'au prochain run (le dernier succès, lui, vient de `job-state.json`).
- Le pipe n'est ouvert que par le service Windows ; les tests exercent un vrai pipe (socket Unix sous Linux) avec une identité simulée. Les règles ACL et la lecture du jeton sont testées par le job Windows de la CI (`WindowsPipeTests`), non exécutables sur Linux.
- Piège : le pipe ne doit jamais rester sans instance en écoute (le nom disparaît avec la dernière instance) : l'instance suivante est créée avant de servir le client connecté.

## Notes 09b-1

- **Projet `BackupHub.Tray`** (Avalonia 12.2.1, MIT ; `Avalonia.Desktop` pour les plateformes, `Avalonia.Headless` dans les tests seulement). Aucune fenêtre : application de zone de notification, `ShutdownMode.OnExplicitShutdown`, une instance par session et par marque (mutex `Local\<serviceName>.tray`). Référence uniquement `BackupHub.Agent.Ipc` : ni le serveur, ni gRPC (test de garde).
- **Transport abstrait** : `IIpcTransport` / `IIpcConnection` (une ligne en entrée, une ligne en sortie). `NamedPipeTransport` pour Windows ; la socket Unix de macOS (phase 11) se branchera sans toucher au reste. `IpcClient` n'offre que les cinq requêtes du contrat (test par réflexion), une connexion courte par requête, une connexion dédiée pour l'abonnement. Ligne de réponse bornée à 1 Mio.
- **`AgentLink`** : lecture du statut, abonnement aux événements (la progression met à jour le pourcentage sans relire le statut ; toute autre fin relit le statut), rafraîchissement toutes les 30 s et à la demande, reconnexion toutes les 10 s quand l'agent ne répond pas (état « service arrêté »).
- **États** (`TrayStateResolver`, fonction pure) : gris, bleu, rouge, orange, vert dans cet ordre de priorité. Retard = échéance dépassée de plus de 15 min sans sauvegarde en cours. Le dernier résultat vit en mémoire côté agent (09a) : après un redémarrage de l'agent, un échec antérieur n'est plus signalé.
- **Menu** : ligne d'état, « Sauvegarder maintenant » (un sous-menu par job actif), « Arrêter la sauvegarde en cours » (visible pendant une sauvegarde seulement, n'arrête que la sauvegarde), « Ouvrir la console », « Ouvrir les journaux » (seulement si `GetLogPath` répond), « À propos » (produit et version de l'agent, sans fenêtre). **Ni « Quitter », ni arrêt, pause ou désactivation du service ou du client** : test de contrat sur les identifiants, les actions et les textes (y compris toutes les ressources). Fermer l'icône n'est pas possible : le client vit avec la session (décision validée), l'utilisateur la masque depuis Windows s'il le souhaite. Un refus (`FORBIDDEN`, `BUSY`...) s'affiche 15 s en ligne inerte du menu (les toasts viennent en 09b-2).
- **Écart de protocole (additif, v1)** : `IpcStatus.serverUrl` (adresse de la console, schéma + hôte + port) pour « Ouvrir la console » sans que le client parle au serveur ; l'ensemble fermé de cinq requêtes est inchangé. Le client n'ouvre que `http(s)` sans identifiants, et un dossier de journaux absolu et existant.
- **Marque** : l'assembly est estampillé comme l'agent (`serviceName` pour le nom du pipe, `windowsProductName` pour l'affichage) ; aucun nom de produit ni texte en dur (`Strings.resx`, français neutre ; anglais et choix de langue en 09b-2). Une seule table de couleurs, `TrayTokens` (valeurs de `DESIGN-SYSTEM.md`), vérifiée par test. Écart de documentation : `WINDOWS-CLIENT.md` demande « bleu animé » alors que `DESIGN-SYSTEM.md` met l'accent en « en cours » : le bleu (`--label-blue`) est retenu, l'orange étant l'avertissement et l'accent variant selon la marque.
- **Télémétrie de build d'Avalonia désactivée** : `Avalonia.BuildServices` (dépendance d'Avalonia) envoie à chaque compilation des données d'usage (nom du projet haché, type de machine, détection de la CI et d'un agent IA...). Sans licence Avalonia le retrait est permis ; `build/AvaloniaNoTelemetry.props` vide `UsedAvaloniaProducts` dans le client et ses tests, donc la tâche ne s'exécute plus, sans variable d'environnement (test de garde). Les deux premières compilations de la session ont tourné avant ce réglage.
- **Rendu** : `TrayPreviewTests` dessine en headless (Skia) les cinq icônes à 16, 24 et 32 px, les infobulles et le menu dans six situations, en clair et en sombre ; `TRAY_SHOTS=<dossier>` enregistre les PNG. La vraie icône de zone de notification et son menu natif ne sont pas capturables hors Windows : vérification à la main (voir ci-dessous).
- **À valider à la main sur Windows 11** : l'icône apparaît dans la zone de notification et se met à jour ; couleurs lisibles sur barre des tâches claire et sombre ; infobulle (127 caractères) ; menu natif ; « Sauvegarder maintenant » et « Arrêter la sauvegarde en cours » avec un compte standard (`allowRunNow = admins` : message de refus) puis administrateur ; « Ouvrir la console » ; service arrêté puis relancé (retour au vert en moins de 10 s) ; tuer le tray ne change rien aux sauvegardes.

## Notes 09b-2

- **Fenêtre d'état** (`StatusWindow`, construite en code, sans XAML) : état en pastille, sauvegarde en cours avec barre de progression, jobs de la machine (dernier résultat, prochaine échéance), bouton « Ouvrir la console », choix de la langue, version de l'agent. Ouverte par un clic sur l'icône ou l'entrée de menu « Afficher l'état » (seule entrée ajoutée au menu, sans effet sur le service). Fermer la fenêtre la **masque** : le client ne se ferme pas. Le seul geste sur une sauvegarde reste l'annulation de celle en cours (`CancelRun`, même demande que le menu). Un test de garde interdit dans tout le code du client `Shutdown`, `Environment.Exit`, `ServiceController`, `net stop` et équivalents.
- **Modèle pur** : `StatusWindowModel` (textes, résultats, pourcentage) et `ToastPolicy` (quand notifier) n'ont aucune dépendance d'interface et sont testés seuls.
- **Toasts** : décision validée, fenêtre Avalonia maison (`ToastWindow`, bas de la zone de travail, sans focus ni bouton de barre des tâches, disparition après 8 s, clic = fenêtre d'état, fondu supprimé si Windows désactive les animations) : aucun paquet de plus et entièrement à la marque. De vrais toasts du centre de notifications Windows demanderaient un paquet et un AUMID posé par le MSI : à reconsidérer en 09c si besoin. Déclencheurs : un job échoue (y compris un nouvel échec du même job), un job réussit après un échec. Première lecture du statut = base de référence (aucune relecture d'anciens échecs à l'ouverture de session), service arrêté sans effet, un seul toast par type (« N sauvegardes ont échoué »). Les événements IPC n'ont ni nom de fichier ni message : seul le nom du job (tiré du statut) est affiché. Annulation : pas de toast.
- **Thème** : `RequestedThemeVariant = Default` donc clair et sombre suivent Windows en direct ; `Avalonia.Themes.Fluent` 12.2.1 (MIT) pour les styles des contrôles, les teintes de survol des boutons passant par les clés de ressources de Fluent pour ne montrer aucune couleur du thème de base. `TrayTokens` porte deux palettes (`Light`, `Dark`) vérifiées par test contre le tableau de `DESIGN-SYSTEM.md`. Les fonds doux sans token (avertissement, accent) sont dérivés par mélange avec la surface. La couleur d'accent n'est jamais utilisée pour un état.
- **Langue** : français neutre, `Strings.en.resx` en satellite ; par défaut la langue de Windows (anglais si l'interface est en anglais, français sinon). Réglage manuel (système, français, anglais) dans la fenêtre d'état, enregistré **par utilisateur** dans `%LOCALAPPDATA%\<serviceName>\tray.json` (fichier absent, illisible, trop gros ou hostile = langue du système ; échec d'écriture ignoré). Un test vérifie les mêmes clés et les mêmes paramètres `{n}` dans les deux langues. `Strings.UiCulture` remplace `CurrentUICulture` comme langue courante ; l'agent ne reçoit rien de ce réglage.
- **Globalisation** : `InvariantGlobalization=false` pour le client et ses tests (le mode invariant de la solution cacherait l'anglais et les formats de date), comme pour l'agent Windows. Le client a besoin d'ICU (présent sur Windows 11, `libicu` sur Linux pour les tests).
- **Marque de construction** : `agent-brand.json` gagne `trayAccent` (facultatif, `#RRGGBB` validé ; défaut de `TrayTokens` si absent ou invalide) et `trayIcon` est enfin utilisé : le fichier voisin du fichier de marque est embarqué dans le client et sert de logo et d'icône de fenêtre (absent : pas de logo, aucun repli codé en dur). `branding/default/tray.ico` ajouté (dérivé de `icon.png`). Le nom du produit vient de l'assembly comme avant. Un test vérifie qu'une fenêtre construite avec une marque de test porte son nom et son accent.
- **Police** : `Plus Jakarta Sans` n'est pas embarquée ; police système (`Segoe UI Variable`) via `TrayTokens.FontFamily` (écart validé avec la maquette).
- **Rendu** : `StatusWindowPreviewTests` dessine la vraie fenêtre (4 situations, clair et sombre, français et anglais) et les toasts ; `TRAY_SHOTS=<dossier>` enregistre les PNG. La fenêtre native, la transparence des toasts et leur position réelle ne sont vérifiables que sur Windows (voir ci-dessous).
- **À valider à la main sur Windows 11** : clic sur l'icône ouvre la fenêtre, la fermeture la masque ; bascule clair/sombre de Windows en direct ; toasts en bas à droite sans voler le focus (échec puis reprise), position avec une barre des tâches en haut ou à gauche, mise à l'échelle 150 %, deux écrans ; changement de langue conservé après redémarrage du client ; aucune animation si Windows les désactive.
