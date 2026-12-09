# Phase 03 : Navigateur de fichiers distant

## Objectif

Depuis l'UI, parcourir l'arborescence de chaque agent (dans ses racines autorisées), niveau par niveau, et préparer une sélection de sources.

## Périmètre

### Agent
- Gestion de `ListDirectory` :
  - chemin vide -> liste des racines autorisées (et, sous Windows, uniquement les lecteurs couverts par une racine) ;
  - normalisation (`Path.GetFullPath`), résolution des liens symboliques et jonctions, comparaison sensible à la casse sous Linux et insensible sous Windows ;
  - rejet `ERROR_FORBIDDEN_PATH` hors racine ou dans une exclusion par défaut (voir `SECURITY.md` S4) ;
  - un seul niveau, tri dossiers puis fichiers, pagination par `page_token` ;
  - métadonnées uniquement, `readable = false` si accès refusé sans faire échouer toute la liste ;
  - aucune lecture de contenu de fichier.
- Tests unitaires exhaustifs de la validation de chemin : `..`, chemins relatifs, liens symboliques sortant de la racine, jonctions Windows, chemins UNC, `\\?\`, casse, caractères Unicode, racine elle-même.

### Serveur
- Corrélation requête/réponse sur le flux : `correlation_id`, `TaskCompletionSource` avec timeout, nettoyage en cas de déconnexion.
- `GET /api/v1/agents/{id}/fs?path=&pageToken=` : 409 si agent hors ligne, 403 si `ERROR_FORBIDDEN_PATH`, 504 sur timeout.
- Audit de chaque consultation (agent + chemin), avec agrégation possible pour éviter l'inondation (ex. une entrée par minute et par dossier).

### Front
- Onglet « Fichiers » du détail agent : arbre paresseux, liste détaillée, fil d'Ariane, pagination, états vide/erreur/hors ligne.
- Sélection multiple conservée pendant la navigation, panneau « Sélection » récapitulatif.
- Le panneau de sélection sera réutilisé par l'éditeur de jobs (phase 04/05) : composant isolé.

## Sous-étapes

| Sous-étape | Contenu | Statut |
|---|---|---|
| 3a | Contrat (`ListDirectory`, `CommandResponse`, `DirectoryListing`, `FsEntry`) ; agent : `PathGuard`, exclusions par défaut, `DirectoryLister`, `CommandDispatcher` dans la boucle `Connect` | Fait |
| 3b | Serveur : file d'envoi par connexion, corrélation et timeout, `GET /api/v1/agents/{id}/fs`, audit agrégé, test de bout en bout | À faire |
| 3c | Front : onglet « Fichiers », sélection multiple, panneau « Sélection » isolé | À faire |

### Notes de la sous-étape 3a

- Règles détaillées dans `PROTOCOL.md`, « Navigateur de fichiers ». Un chemin non canonique (`..`, `.`, séparateur doublé, relatif, UNC, périphérique, flux alternatif) répond `ERROR_INVALID` ; hors racine ou exclu, `ERROR_FORBIDDEN_PATH`.
- Résolution par le système : `realpath` (libc) sous Linux, `GetFinalPathNameByHandle` sous Windows (liens, jonctions, noms 8.3, casse), par `LibraryImport` (`AllowUnsafeBlocks` dans le projet agent). Aucun paquet ajouté.
- Les éléments exclus sont masqués des listes ; un lien est listé `SYMLINK`, jamais suivi au listage, et s'ouvre s'il reste dans les racines (chemin affiché : le chemin logique sous la racine).
- Jeton de page sans état (clé de la dernière entrée) ; la page est sélectionnée par un tas borné, sans trier tout le dossier en mémoire.
- `readable` : `access(2)` sous Unix (rien n'est ouvert), ouverture sans lecture de données sous Windows. Test « FIFO » : lister un dossier contenant un tube nommé ne bloque pas, preuve qu'aucune entrée n'est ouverte en lecture.
- Le serveur n'envoie encore aucune requête : le flux accepte `response` côté agent ; le serveur le traitera en 3b (aujourd'hui, un message autre que `Heartbeat` y ferme le flux en `INVALID_ARGUMENT`).

## Critères d'acceptation

- [ ] Navigation fluide sur un dossier de plus de 10 000 entrées (pagination, pas de blocage UI).
- [x] Tous les cas d'évasion de racine listés ci-dessus sont rejetés (tests agent, Linux et Windows en CI matrix). *(3a : `PathGuardTests`, job .NET Ubuntu et Windows)*
- [ ] Un fichier illisible n'empêche pas l'affichage du reste du dossier.
- [ ] Agent hors ligne : message clair dans l'UI, pas d'attente infinie.
- [x] Aucune commande permettant de lire le contenu d'un fichier n'existe dans le protocole (revue). *(3a : revue automatisée `BrowsingContractTests`)*
