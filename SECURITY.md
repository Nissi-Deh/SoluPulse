# Signaler une vulnérabilité

SoluPulse installe un service qui tourne avec les droits SYSTEM : une faille peut permettre de prendre le contrôle d'un PC. Merci de nous la signaler en privé avant toute publication.

## Comment signaler

- Utilisez le bouton **« Report a vulnerability »** de l'onglet *Security* du dépôt GitHub (signalement privé).
- À défaut, écrivez à l'équipe Solutech en indiquant « Sécurité SoluPulse » dans l'objet.

Merci d'indiquer :

1. la version de SoluPulse et de Windows ;
2. le composant concerné (service, application, canal nommé, installeur, règles) ;
3. les étapes pour reproduire le problème et son impact (élévation de privilèges, contournement de la validation, fuite de données…).

## Nos engagements

| Étape | Délai visé |
| --- | --- |
| Accusé de réception | 3 jours ouvrés |
| Première évaluation | 10 jours ouvrés |
| Correctif pour une faille critique | 30 jours |

Nous vous tenons informé de l'avancement et nous vous citons dans les notes de version si vous le souhaitez. Nous demandons de ne pas publier les détails avant la sortie du correctif.

## Périmètre

Sont notamment concernés : tout moyen d'exécuter une action sans la validation de l'utilisateur présent, d'exécuter autre chose qu'une action du catalogue, d'accéder au canal nommé depuis un autre compte ou depuis le réseau, de modifier le journal d'audit sans détection, ou d'obtenir des données personnelles que SoluPulse ne devrait pas collecter.

## Modèle de sécurité

Ce que SoluPulse garantit, et ce qu'il ne garantit pas :

- **La frontière est le compte Windows.** Tout programme lancé dans la session d'un utilisateur peut essayer de parler au service. Un compte standard peut lire l'état du PC et ses propres données, régler les notifications et agir sur ses propres fichiers. Tout ce qui modifie le PC entier demande un compte administrateur. Chaque méthode du service déclare le droit exigé ; une méthode sans déclaration est refusée.
- **La vérification du programme appelant n'est pas une frontière.** Le service n'accepte que l'application SoluPulse installée, mais un programme malveillant déjà présent dans la session peut se faire passer pour elle. Ce contrôle réduit les abus, il ne remplace pas les droits.
- **Un administrateur du PC peut tout faire**, comme pour tout logiciel Windows. Avec le contrôle de compte d'utilisateur (UAC), SoluPulse accepte un administrateur sans demander d'élévation : un programme malveillant dans la session d'un administrateur pourrait donc lancer une correction du catalogue. Pour l'usage quotidien, un compte standard est plus sûr.
- **Le mode simplifié protège des erreurs, pas d'un administrateur décidé**, qui peut désinstaller SoluPulse ou modifier sa base.
- **L'application vérifie aussi le service.** Une fois installée, elle ne parle qu'à un canal ouvert par SYSTEM ou par un administrateur : un autre programme ne peut pas se faire passer pour le service et recevoir le code du technicien.
- **Le dossier de données n'est utilisé que s'il appartient à Windows ou aux administrateurs.** Sinon, il est mis de côté (renommé en `.ecarte-…`, jamais supprimé) et le service repart d'un dossier neuf.
- **Le journal d'audit signale les modifications, il ne les empêche pas.** Chaque entrée est liée à la précédente, et son empreinte est recopiée dans le journal « Application » de Windows. Changer ou retirer une entrée se voit, même en recalculant toute la chaîne, tant que ce journal n'a pas été effacé. Une purge n'est acceptée que si elle a laissé sa trace et ne porte sur aucune entrée récente. Les empreintes que la base ne reconnaît pas sont signalées, par exemple après une réinstallation. La clé qui les scelle est dans la base protégée : un administrateur peut donc tout falsifier, ou effacer les deux et repartir de zéro. Windows retire aussi les événements les plus anciens quand son journal est plein : les entrées correspondantes ne sont alors protégées que par la chaîne.
