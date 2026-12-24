# Données relevées par SoluPulse

Ce document dit ce que SoluPulse lit sur votre PC, pourquoi, à quelle fréquence, et combien de temps il le garde.

**L'essentiel :**

- **Aucune mesure ne quitte le PC.** SoluPulse n'a ni serveur, ni compte à créer, ni statistiques d'utilisation. Il contacte toutefois quelques services extérieurs, par exemple pour savoir s'il existe une nouvelle version : voir [Échanges avec Internet](#échanges-avec-internet).
- Les données sont rangées sur le PC, dans `C:\ProgramData\SoluPulse`. Seuls Windows et les administrateurs peuvent ouvrir ce dossier.
- Vous pouvez les consulter et les effacer : voir [Vos droits](#vos-droits).

## Ce que SoluPulse ne relève jamais

- vos mots de passe, vos cookies et l'historique de vos navigateurs ;
- vos frappes au clavier et des images de votre écran ;
- les sites que vos programmes contactent ;
- la clé de récupération BitLocker (SoluPulse vérifie seulement qu'elle existe) ;
- les adresses MAC (l'identifiant d'une carte réseau) de ce PC, et le numéro de série de ses composants dans l'inventaire.

**Vos documents, photos, vidéos et courriels** ne sont pas lus par les relevés automatiques. Une seule fonction analyse leur contenu, et seulement quand un administrateur la lance : la [récupération de fichiers supprimés](#fichiers-supprimés).

Trois précisions, pour être exact :

- SoluPulse **ouvre** quelques fichiers pour y chercher un danger : les réglages de Chrome, Edge et Brave, et, sur une clé USB, les raccourcis et le fichier `autorun.inf` de la racine.
- La liste des **sites autorisés à vous envoyer des notifications** est relevée. Elle montre donc quelques sites que vous avez visités.
- Un numéro de série peut apparaître dans deux cas : un disque branché ([affiché, pas enregistré](#disques-branchés)), et l'identifiant d'un périphérique ou d'un disque que Windows nomme ainsi ([détail](#journal-des-corrections)).

## Combien de temps

Les tableaux utilisent ces deux mots :

| Mot | Ce que cela veut dire |
| --- | --- |
| **Historique** | Des nombres datés. Gardés en détail 90 jours (réglable de 7 à 365 jours), puis en moyennes par heure pendant 2 ans |
| **Dernier relevé** | Des noms et des listes. Chaque nouveau relevé remplace le précédent : aucun historique |

## Relevés automatiques

### Matériel et performances

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Températures, ventilateurs, tensions, consommation et fréquences ; charge et mémoire des cartes graphiques | Surchauffe, ventilateur ou alimentation en panne | 30 s | Historique ; tableau des capteurs : dernier relevé |
| Processeur, mémoire, activité des disques, plan d'alimentation, durée depuis le démarrage | Lenteurs | 30 s (activité des disques : 2 min) | Historique |
| Nom des 5 programmes les plus gourmands en processeur et des 5 plus gourmands en mémoire | Dire ce qui ralentit le PC | 30 s | Dernier relevé |
| Session verrouillée ou non ; programme qui occupe le processeur sans raison visible (nom, chemin, part du processeur) ; programme dont la mémoire grossit (nom, vitesse) | Mineur de cryptomonnaie, fuite de mémoire | 5 min | Nombres : historique. Noms : dernier relevé |
| Batterie : capacité, cycles, charge. Onduleur : nom, charge, autonomie | Usure | 1 h | Historique ; dernier relevé |
| Santé des disques : modèle, taille, version interne (firmware), usure, heures, erreurs | Prévenir une panne | 6 h | Historique ; dernier relevé |
| Page **Mon PC** : fabricant et modèle du PC, carte mère, BIOS, processeur, mémoire, cartes graphiques, écrans, cartes réseau, audio, caméras, lecteurs biométriques ; **nom des imprimantes et des appareils Bluetooth associés** | Décrire le PC | 6 h | Dernier relevé |

Le nom d'un appareil Bluetooth contient souvent un prénom (« Casque de Léa »).

### Espace disque et fichiers

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Disques internes : lettre, nom, taille, espace libre | Disque plein | 5 min | Historique ; dernier relevé |
| Place occupée par catégorie : Documents, Téléchargements, Bureau, Images, Vidéos, Musique, Docker, fichiers temporaires, corbeille, fichiers de Windows… Tous les comptes sont additionnés, **aucun nom de fichier n'est relevé** | Dire ce qui remplit le disque | 24 h, et après un nettoyage | Dernier relevé |
| **Noms des fichiers créés ou renommés** dans Bureau, Documents, Images, Vidéos, Musique, Téléchargements et OneDrive de tous les comptes | Reconnaître un rançongiciel, qui renomme beaucoup de fichiers d'un coup | En continu | **Noms jamais enregistrés** : ils sont examinés puis oubliés. Un dossier qui contient une demande de rançon est retenu 10 minutes en mémoire. Restent le nombre de dossiers surveillés et l'alerte |
| Clés USB et cartes : lettre, **noms des fichiers suspects à la racine**, nombre de dossiers cachés | Virus « raccourci » | 1 min | Nombre : historique. Noms : dernier relevé |

### Applications

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Applications installées : nom, éditeur, version, taille, date d'installation, **date de dernière utilisation**, commande de désinstallation | Proposer de retirer celles qui ne servent plus | 12 h | Dernier relevé |
| Programmes lancés au démarrage : nom, emplacement, actif ou non | Démarrage lent | 1 h | Dernier relevé |

La dernière utilisation vient de Windows. Elle ne dit pas **quel compte** a utilisé l'application, mais renseigne sur les habitudes des personnes qui partagent le PC.

### Windows

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Écrans bleus, arrêts brutaux, coupures de courant, plantages, erreurs de disque et de matériel, Wi-Fi coupé, durée du démarrage. Pour les événements récents : type, date, source et numéro | Trouver la cause d'une panne | 10 min | Nombres : historique. Liste : dernier relevé |
| **Nombre** de connexions à distance refusées en 24 h (ni nom, ni adresse) | Attaque par Bureau à distance | 10 min | Historique |
| Services arrêtés, périphériques en erreur, redémarrage en attente, version de Windows, **nom de l'ordinateur** | Expliquer les alertes | 1 h | Nombres : historique. Noms : dernier relevé |
| Mises à jour en attente ou en échec (titres), date de la dernière réussie | Windows pas à jour | 24 h | Nombres : historique. Titres : dernier relevé |
| Points de restauration, outil de secours, **logiciels de sauvegarde trouvés**, date de l'Historique des fichiers, dossiers protégés par OneDrive, fin de support, âge du BIOS | Savoir si le PC peut être réparé et vos fichiers retrouvés | 6 h | Historique ; dernier relevé |
| Tendances calculées à partir de l'historique | Prévoir un disque plein ou une usure | 3 h | Historique |

### Sécurité

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Antivirus et pare-feu (nom, état), Microsoft Defender, démarrage sécurisé, contrôle de compte, BitLocker, puce TPM | Protection coupée ou dépassée | 30 min | Historique ; dernier relevé |
| **Exclusions de Defender** jugées dangereuses (dossier, fichier ou programme ignoré par l'antivirus) | Cachette fréquente de virus | 1 h | Dernier relevé |
| **Programmes au démarrage et tâches planifiées suspects** : nom, chemin du programme et raison, sans les arguments de la commande | Logiciel malveillant | 1 h | Dernier relevé |
| **Sites autorisés à envoyer des notifications** (30 au plus) et **extensions suspectes** (nom), dans Chrome, Edge et Brave, pour tous les comptes | Fausses alertes et publicités | 1 h | Dernier relevé |
| **Noms des Wi-Fi sans mot de passe** auxquels le PC se connecte seul | Faux réseau qui imite un vrai | 1 h | Dernier relevé |
| **Proxy**, **serveurs DNS réglés à la main**, **lignes suspectes du fichier hosts** (adresse et site) | Connexion détournée | 1 h | Dernier relevé |
| Bureau à distance activé ou non ; logiciels à faille connue (nom, version) | Portes ouvertes | 1 h | Dernier relevé |

Le nombre d'éléments trouvés va dans l'historique. Un chemin peut contenir le nom d'un compte Windows, par exemple `C:\Users\lea\…`.

### Réseau

| Quoi | Pourquoi | Fréquence | Durée |
| --- | --- | --- | --- |
| Temps de réponse et pertes vers la box et vers deux serveurs Internet, réponse du DNS, signal Wi-Fi, quantité totale reçue et envoyée | Connexion lente ou coupée | 2 min | Historique |
| Cartes réseau actives : nom, type, vitesse | Expliquer les alertes | 2 min | Dernier relevé |

## À votre demande seulement

| Quoi | Ce qui se passe | Ce qui est gardé |
| --- | --- | --- |
| **Test de débit** | Mesure la réception, l'envoi et le temps de réponse | Ces trois nombres, dans l'historique |
| **Wi-Fi alentour** | Affiche le nom, le canal et la force des réseaux proches. Windows peut demander l'accès à la position : ces noms permettent de la deviner | Rien |
| **Appareils du réseau** | Interroge les adresses du réseau local (254 au plus) ; affiche l'adresse, le nom et le fabricant | Voir ci-dessous |
| **Gros fichiers** | Affiche le nom, la taille et la date de vos propres fichiers de plus de 100 Mo | Si vous en supprimez : leur nombre, leur taille et une empreinte de leur chemin, dans le journal |
| **Test du micro** | Écoute 3 secondes, affiche le niveau sonore | Rien |
| **Test du clavier** | Affiche les touches appuyées dans la fenêtre du test | Rien |
| **Test de la caméra** | Ouvre l'application Caméra de Windows | Rien par SoluPulse |
| **Vitesse du disque** | Écrit un fichier de 512 Mo, le relit, puis le supprime | Rien |

**Appareils du réseau.** SoluPulse ne garde que les appareils auxquels **vous** donnez un nom : ce nom et une empreinte de leur adresse MAC (un code qui permet de reconnaître l'appareil ; l'adresse elle-même n'est pas écrite). Ce fichier est propre à votre compte : `%LocalAppData%\SoluPulse\appareils-connus.json`. Il reste jusqu'à ce que vous le supprimiez.

## Disques branchés

La page **Disques et clés USB** lit, quand vous l'ouvrez, les disques externes, clés et cartes : modèle, numéro de série, taille, santé, volumes, et la version de Windows qui s'y trouve. Tout cela est affiché, sans être enregistré. Avant un test, le disque est reconnu par son numéro de série, sa taille et son modèle, pour ne pas en tester un autre par erreur.

Si le disque contient un Windows qui ne démarre plus et que vous lancez son diagnostic, SoluPulse lit dans ce Windows, sans rien y écrire : l'état du démarrage, les mises à jour bloquées, les pilotes récents et les derniers écrans bleus. Il n'ouvre pas les documents. Si ce PC appartient à quelqu'un d'autre, demandez-lui son accord.

Les tests d'écriture créent leurs propres fichiers dans l'espace libre, puis les suppriment. Le journal garde le type de test, le modèle et la lettre du disque, la date et le compte qui l'a lancé.

## Fichiers supprimés

La page **Fichiers supprimés** ne fait rien sans votre demande, et seul un administrateur peut s'en servir.

**Ce qui est lu.** La recherche rapide lit la liste des fichiers du support choisi, y compris les traces d'une corbeille vidée, et de courts extraits pour estimer les chances. La recherche approfondie lit directement le contenu brut du support, sans passer par les droits de Windows. Les zones des fichiers encore présents sont sautées ; si Windows ne sait plus lire le support, tout est lu et des fichiers présents peuvent apparaître. Le support est ouvert en lecture seule : rien n'y est écrit. Les résultats montrent le nom, le dossier, la taille et la date des fichiers effacés par **tous les comptes** qui ont utilisé ce support, donc aussi ceux des autres personnes qui partagent ce PC. S'il appartient à quelqu'un d'autre, demandez-lui son accord.

**Ce qui est gardé en mémoire.** La liste des fichiers trouvés (200 000 au plus) reste dans la mémoire du service et n'est jamais enregistrée sur le disque par SoluPulse. **Rien n'est envoyé sur Internet** : ni les noms, ni les contenus. Seul le compte qui a lancé la recherche peut la voir. Elle est oubliée quand vous changez de page, quand vous quittez SoluPulse, quand le service s'arrête, ou après 30 minutes sans demande de l'application. Une recherche en cours s'arrête aussi dans ce dernier cas. Tant que la page reste ouverte, même fenêtre fermée, l'application fait une petite demande toutes les 10 minutes pour garder les résultats. Le temps de veille du PC n'est en principe pas compté.

**Ce qui est copié.** Seuls les fichiers cochés sont copiés, dans le dossier que vous choisissez sur un autre support. Ces copies sont à vous : SoluPulse ne les supprime pas.

**Ce qui est écrit au journal.** Pour une recherche : son type, la lettre et le modèle du support, la date et le compte. Pour une copie : son début, puis le nombre de fichiers lus. **Aucun nom de fichier** n'est écrit, ni dans ce journal, ni dans les journaux techniques.

Les limites de cette fonction (SSD, fichiers en morceaux, compressés ou chiffrés) sont décrites dans [fonctionnalites.md](fonctionnalites.md#4-application-de-bureau).

## Alertes et notifications

Une **alerte** garde la règle déclenchée, l'élément concerné (la lettre ou le modèle d'un disque, par exemple), la gravité, les dates et la valeur mesurée. Elle ne contient pas de nom de compte. Si vous l'ignorez ou si elle passe en observation, SoluPulse garde cette décision, ses dates et le nombre d'incidents à ce moment. La **liste des programmes gourmands**, ouverte depuis une alerte, est lue sur le moment et n'est pas enregistrée. Le détail affiché à côté vient du dernier relevé, qui peut contenir un chemin avec un nom de compte.

Une **notification** affiche le titre et la première phrase de l'alerte. Elle passe par Windows, qui la garde dans son centre de notifications.

## Journal des corrections

| Quoi | Pourquoi | Durée |
| --- | --- | --- |
| Pour chaque correction : action, choix faits, **compte Windows** qui l'a validée, dates, résultat | Savoir qui a changé quoi | 2 ans |
| De quoi annuler : ancien réglage, noms des dossiers renommés ou des fichiers mis à l'écart | Bouton **Annuler** | 2 ans |
| Tests de disque, recherches et copies de fichiers supprimés (sans aucun nom de fichier), captures du système, mises à jour de SoluPulse, changement du mode du processeur, mode simplifié, demandes refusées, alerte ignorée ou remise dans la liste (avec le **compte Windows** qui l'a demandé) | Même raison | 2 ans |

Certains choix sont plus parlants que d'autres : déplacer un dossier garde son ancien et son nouveau chemin, avec le nom du compte ; réinstaller un pilote garde l'identifiant du périphérique, qui contient parfois son numéro de série.

Chaque entrée du journal a une empreinte, un nombre sans donnée personnelle. Elle est recopiée dans le journal « Application » de Windows pour qu'une modification se voie.

## Où sont les données, et jusqu'à quand

| Emplacement | Contenu | Effacement automatique |
| --- | --- | --- |
| `C:\ProgramData\SoluPulse\data` | Base de données : historique, derniers relevés, alertes, journal, réglages ; réglage d'origine du processeur | Historique et journal : durées ci-dessus. **Alertes : aucun**, elles servent à repérer les pannes qui reviennent |
| `C:\ProgramData\SoluPulse\logs` | Journaux techniques, pour comprendre une panne de SoluPulse. Ils contiennent des **noms de comptes Windows** | Au-delà de 5 fichiers de 10 Mo, le plus ancien est supprimé |
| `C:\ProgramData\SoluPulse\Quarantaine` | Fichiers piégés retirés d'une clé USB | **Aucun** : ils permettent d'annuler |
| `C:\ProgramData\SoluPulse\Sauvegardes` | Copie des pilotes retirés d'un disque branché | **Aucun** : même raison |
| `C:\ProgramData\SoluPulse` (le reste) | Listes de détection, installeur d'une mise à jour, fichiers de travail | Remplacés ou supprimés après usage |
| `C:\ProgramData\SoluPulse.ecarte-…` (rare) | Dossier du même nom créé par un autre compte avant SoluPulse, mis de côté sans être lu | **Aucun** : à vérifier, puis à supprimer par un administrateur |
| `%LocalAppData%\SoluPulse`, dans chaque compte | Langue, dernier résumé et dernière version annoncés, appareils que vous avez nommés | Aucun |

La base garde aussi, dans ses réglages, le code du technicien (mode simplifié) sous une forme qui ne permet pas de le relire directement.

## Qui voit quoi sur ce PC

- Un **compte standard** voit ses propres données et celles de la machine, dans l'application.
- Un **administrateur** voit tout, y compris les relevés et corrections des autres comptes. Il peut aussi ouvrir les fichiers.

Si d'autres personnes utilisent ce PC, dites-leur que SoluPulse y est installé.

## Échanges avec Internet

Tout serveur contacté voit l'**adresse IP** de votre connexion : c'est inévitable, et une adresse IP est une donnée personnelle. SoluPulse n'y ajoute ni identifiant, ni nom, ni mesure. Les destinataires appliquent leur propre politique de confidentialité et peuvent se trouver hors de l'Union européenne.

| Destinataire | Pourquoi | Ce qui est transmis | Quand | Comment l'éviter |
| --- | --- | --- | --- | --- |
| **GitHub** (Microsoft) : `api.github.com`, `raw.githubusercontent.com` | Savoir s'il existe une nouvelle version, et recevoir les listes de détection signées | Adresse IP, version de SoluPulse | Une fois par jour, et quand vous cliquez sur **Vérifier maintenant** | **Paramètres > Mises à jour de SoluPulse** : choisir « Vérifier seulement quand je le demande » |
| **GitHub** : `github.com` et son serveur de fichiers | Télécharger une nouvelle version | Adresse IP, version de SoluPulse | Quand vous cliquez sur **Installer la mise à jour** | Ne pas cliquer : rien n'est téléchargé sans votre demande |
| Autorité de certification de l'installeur | Vérifier que son certificat n'a pas été révoqué | Adresse IP, certificat vérifié | Pendant cette installation | Idem |
| **Cloudflare** : `1.1.1.1` ; **Google** : `8.8.8.8` | Savoir si Internet répond (ping) | Adresse IP | Toutes les 2 minutes | **Paramètres > Données et confidentialité** : couper les tests de connexion Internet |
| Votre serveur DNS, pour le nom `www.msftconnecttest.com` | Savoir si les noms de sites sont trouvés | La demande de ce nom | Toutes les 2 minutes | Même réglage |
| Votre serveur DNS, pour les appareils de votre réseau | Trouver le nom de chaque appareil | L'adresse locale de chaque appareil trouvé (par exemple `192.168.1.20`) | Quand vous lancez la recherche d'appareils, page **Internet et Wi-Fi** | Ne pas lancer la recherche |
| **Cloudflare** : `speed.cloudflare.com` | Test de débit | Adresse IP, et des données de remplissage sans contenu (34 Mo au plus) | Quand vous lancez le test, page **Internet et Wi-Fi** | Ne pas lancer le test |
| Sources de **winget** (Microsoft par défaut), puis site de l'éditeur | Lister et installer les mises à jour de vos logiciels | Ce que winget transmet lui-même : adresse IP, logiciel demandé | Quand vous utilisez les mises à jour de la page **Applications** | Ne pas utiliser cette fonction |
| **Windows Update** et Microsoft Defender | Mises à jour en attente, réparations de Windows, définitions de l'antivirus | Ce que Windows transmet lui-même | Une fois par jour, et pendant les corrections que vous validez | Réglages de Windows |

Si la vérification quotidienne est coupée, SoluPulse continue de fonctionner, mais ses listes de firmwares dangereux et de logiciels à faille connue ne sont plus mises à jour.

## Vos droits

Vos données restent sur votre PC. L'auteur de SoluPulse ne les reçoit pas et ne peut ni les lire, ni les corriger, ni les effacer à distance : c'est vous qui en gardez la maîtrise. Sur le PC d'une entreprise ou d'une association, adressez-vous à la personne qui le gère.

**Les consulter** : dans l'application, pages **Mon PC**, **Problèmes à régler**, **Évolution des mesures**, **Corrections effectuées**, **Applications** et **Détails de Windows**. Un administrateur peut aussi ouvrir le dossier `C:\ProgramData\SoluPulse`.

**En garder moins** : dans **Paramètres > Données et confidentialité**, réduisez la durée du détail des mesures ou coupez les tests de connexion Internet.

**Tout effacer** : désinstaller SoluPulse **ne supprime pas** ses données, pour que vous les retrouviez si vous le réinstallez. Pour les effacer :

1. Désinstallez SoluPulse : *Paramètres Windows > Applications > SoluPulse > Désinstaller*.
2. Avec un compte administrateur, supprimez le dossier `C:\ProgramData\SoluPulse`. Il est caché : tapez son chemin dans la barre d'adresse de l'Explorateur. Cela efface aussi la quarantaine et tout l'historique, sans retour possible.
3. Dans chaque compte Windows, supprimez le dossier `%LocalAppData%\SoluPulse` (tapez ce chemin de la même façon).

Les empreintes copiées dans le journal « Application » de Windows restent jusqu'à ce que Windows les remplace. Elles ne contiennent aucune donnée personnelle.

**Une question** : ouvrez un ticket sur la [page du projet](https://github.com/Nissi-Deh/SoluPulse). Les tickets sont publics : n'y mettez ni nom, ni capture d'écran, ni fichier contenant des données personnelles. **Une fuite ou une faille** : signalez-la en privé, comme l'explique [SECURITY.md](../SECURITY.md).
