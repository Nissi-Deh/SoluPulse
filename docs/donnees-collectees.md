# Données collectées par SoluPulse

Liste publiée conformément à l'exigence ENF-CONF-02 (minimisation). **Aucune de ces mesures ne quitte le PC.** SoluPulse n'a ni serveur, ni compte, ni statistiques d'utilisation. Quelques fonctions contactent toutefois des services extérieurs : elles sont décrites dans [Échanges avec Internet](#échanges-avec-internet). Les données sont stockées dans `%ProgramData%\SoluPulse\data\solupulse.db`, lisible uniquement par le système et les administrateurs ; l'application y accède à travers le service.

## Ce que SoluPulse ne collecte jamais

- le contenu de vos fichiers, documents, photos ou courriels ;
- votre historique de navigation ;
- vos frappes clavier, captures d'écran ou mots de passe ;
- la ligne de commande des programmes (seul leur nom est relevé) ;
- les numéros de série des composants de ce PC et les adresses MAC des cartes réseau (le numéro de série d'un disque branché est affiché, sans être enregistré : voir [Disques branchés](#disques-branchés)).

## Mesures

| Domaine | Mesures | Fréquence |
| --- | --- | --- |
| Capteurs | Températures processeur, carte graphique, carte mère et disques ; vitesse des ventilateurs ; consommation et fréquence du processeur ; charge, mémoire vidéo et consommation des cartes graphiques | 30 s |
| Performances | Utilisation processeur, mémoire, activité disque ; plan d'alimentation ; durée depuis le démarrage | 30 s |
| Espace disque | Espace libre et taille de chaque volume fixe | 5 min |
| Réseau | Latence et perte vers la box et vers deux sondes Internet (1.1.1.1, 8.8.8.8), temps de résolution DNS, signal Wi-Fi, débit reçu et envoyé (volume total, jamais le contenu ni les destinations) | 2 min |
| Événements | Nombre d'écrans bleus et d'arrêts brutaux (7 jours), de plantages d'applications et d'erreurs disque (24 h), durée du dernier démarrage | 10 min |
| Batterie | Capacité d'origine et actuelle, cycles, charge, branchement secteur | 1 h |
| Inventaire | Nombre de programmes au démarrage, services automatiques arrêtés, périphériques en erreur, redémarrage en attente | 1 h |
| Santé des disques | État de santé Windows, usure, heures de fonctionnement, erreurs non corrigées, attributs SMART 5, 197, 198 | 6 h |
| Windows Update | Nombre et titres des mises à jour en attente | 24 h |
| Sécurité | Antivirus actif et à jour, âge des définitions et de la dernière analyse de Microsoft Defender, pare-feu par type de réseau, démarrage sécurisé, contrôle de compte d'utilisateur, chiffrement BitLocker du disque système, puce TPM | 30 min |
| Matériel | Nombre de barrettes de mémoire et d'emplacements libres, nombre d'écrans | 6 h |

## Échanges avec Internet

Tout serveur contacté voit l'**adresse IP** de votre connexion : c'est inévitable, et une adresse IP est une donnée personnelle. SoluPulse n'y ajoute ni identifiant, ni nom, ni mesure. Les destinataires appliquent leur propre politique de confidentialité et peuvent se trouver hors de l'Union européenne.

| Destinataire | Pourquoi | Ce qui est transmis | Quand | Comment l'éviter |
| --- | --- | --- | --- | --- |
| **GitHub** (Microsoft) : `api.github.com`, `raw.githubusercontent.com` | Savoir s'il existe une nouvelle version, et recevoir les listes de détection signées | Adresse IP, version de SoluPulse | Une fois par jour, et quand vous cliquez sur **Vérifier maintenant** | **Paramètres > Mises à jour de SoluPulse** : choisir « Vérifier seulement quand je le demande » |
| **GitHub** : `github.com` et son serveur de fichiers | Télécharger une nouvelle version | Adresse IP, version de SoluPulse | Quand vous cliquez sur **Installer la mise à jour** | Ne pas cliquer : rien n'est téléchargé sans votre demande |
| Autorité de certification de l'installeur | Vérifier que son certificat n'a pas été révoqué | Adresse IP, certificat vérifié | Pendant cette installation | Idem |
| **Cloudflare** : `1.1.1.1` ; **Google** : `8.8.8.8` | Savoir si Internet répond (ping) | Adresse IP | Toutes les 2 minutes | **Paramètres > Données et confidentialité** : couper les tests de connexion Internet |
| Votre serveur DNS, pour le nom `www.msftconnecttest.com` | Savoir si les noms de sites sont trouvés | La demande de ce nom | Toutes les 2 minutes | Même réglage |
| **Cloudflare** : `speed.cloudflare.com` | Test de débit | Adresse IP, et des données de remplissage sans contenu (34 Mo au plus) | Quand vous lancez le test, page **Réseau** | Ne pas lancer le test |
| Sources de **winget** (Microsoft par défaut), puis site de l'éditeur | Lister et installer les mises à jour de vos logiciels | Ce que winget transmet lui-même : adresse IP, logiciel demandé | Quand vous utilisez les mises à jour de la page **Applications** | Ne pas utiliser cette fonction |
| **Windows Update** et Microsoft Defender | Mises à jour en attente, réparations de Windows, définitions de l'antivirus | Ce que Windows transmet lui-même | Une fois par jour, et pendant les corrections que vous validez | Réglages de Windows |

Si la vérification quotidienne est coupée, SoluPulse continue de fonctionner, mais ses listes de firmwares dangereux et de logiciels à faille connue ne sont plus mises à jour.

## Inventaire

Pour expliquer les alertes, SoluPulse garde le dernier relevé de : nom et emplacement des programmes au démarrage, nom des services arrêtés, nom des périphériques en erreur, modèle et type des disques, volumes, édition et version de Windows, nom de l'ordinateur, nom des 5 programmes les plus gourmands, cartes réseau actives, titres des mises à jour en attente, date et source des derniers événements critiques.

Pour la page **Mon PC** : fabricant et modèle du PC, carte mère et version du BIOS, processeur (modèle, cœurs, fréquence, cache), barrettes de mémoire (emplacement, taille, type, fréquence, fabricant, référence), cartes graphiques (modèle, version du pilote, résolution), écrans (modèle, fabricant, année), cartes réseau (modèle, état, débit), périphériques audio, caméras, Bluetooth (adaptateur et noms des appareils associés), lecteurs biométriques, imprimantes (nom), état des protections de sécurité, et le tableau de tous les capteurs lus (nom et valeur).

## Disques branchés

La page **Disques branchés** lit, quand vous l'ouvrez, les disques externes, clés et cartes : modèle, numéro de série, taille, santé, volumes, et la version de Windows qui s'y trouve. Le numéro de série sert à reconnaître le bon disque avant un test. Tout cela est affiché, sans être enregistré.

Si le disque contient un Windows qui ne démarre plus et que vous lancez son diagnostic, SoluPulse lit dans ce Windows, sans rien y écrire : l'état du démarrage, les mises à jour bloquées, les pilotes récents et les derniers écrans bleus. Il n'ouvre pas les documents. Si ce PC appartient à quelqu'un d'autre, demandez-lui son accord.

Les tests d'écriture créent leurs propres fichiers dans l'espace libre, puis les suppriment. Le journal d'audit garde le type de test, le modèle et la lettre du disque, la date et le compte qui l'a lancé.

## Journal des corrections

Pour chaque correction : action, paramètres choisis, compte Windows qui l'a validée, horodatages, résultat, et la sauvegarde nécessaire pour l'annuler (valeur de registre, réglage DNS, plan d'alimentation, noms de dossiers renommés).

## Durée de conservation

- Mesures détaillées : 90 jours par défaut (réglable de 7 à 365 jours), puis moyennes horaires pendant 2 ans.
- Inventaire : seul le dernier relevé est gardé.
- Corrections et journal d'audit : **2 ans**, puis suppression automatique. Ils contiennent un nom de compte Windows. Cette durée permet d'annuler une correction, de comprendre une panne ancienne et de savoir qui a modifié le PC. La suppression est elle-même inscrite au journal, avec le nombre d'entrées retirées.
- Alertes : conservées tant que SoluPulse est installé. Elles ne nomment pas de compte et servent à repérer les pannes qui reviennent.
- Empreintes du journal d'audit copiées dans le journal « Application » de Windows : des nombres sans donnée personnelle, effacés par Windows quand ce journal est plein.

À la désinstallation, le dossier `%ProgramData%\SoluPulse` est conservé pour garder l'historique en cas de réinstallation ; il peut être supprimé à la main.
