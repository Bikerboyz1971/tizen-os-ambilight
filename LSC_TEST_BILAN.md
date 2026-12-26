# Ambilight LSC — 1.6.0 TEST
Date : 26 décembre 2026. **Sources pour compilation TEST, pas un WGT signé ni un résultat de compilation TV.**

## Référence et périmètre
Archive fournie tizen-os-ambilight-main.zip (version 1.6.0, licence MIT). Les 16 fichiers Gemini ont été assemblés sur une copie de cette archive. Aucun fichier original n'est supprimé. Quatre nouveaux fichiers de code/workflow, quinze fichiers originaux modifiés, plus ce bilan. Les composants ESP32, HyperHDR, capture, packaging, version et licences d'origine sont conservés. Le projet 1.4.2 antérieurement testé n'est pas la référence de ce ZIP.

| Fichier Gemini (suffixe timestamp) | Chemin dans le projet |
|---|---|
| 9749062 | .github/workflows/tizen-lsc-wgt.yml |
| 9755581 | .github/tv-service-check/Tests/ServiceTests.csproj |
| 9762545 | tv/app/src/screens/Outputs.tsx |
| 9785569 | tv/app/src/screens/hyperhdr.tsx |
| 9795813 | packages/protocol/src/service.ts |
| 9805136 | protocol/schemas/service/status.schema.json |
| 9810972 | protocol/schemas/service/outputs.schema.json |
| 9815305 | protocol/schemas/service/command-request.schema.json |
| 9820249 | tv/service/res/ambilight.json |
| 9837670 | tv/service/Service_App.cs |
| 9847434 | tv/service/ServiceStatus.cs |
| 9854547 | tv/service/ServiceCommands.cs |
| 9864976 | tv/service/OutputConfig.cs |
| 9877578 | tv/service/LscTuyaOutput.cs |
| 9888066 | tv/service/Tuya35Protocol.cs |
| 9894516 | tv/service/Tuya35Crypto.cs |

## Audit et corrections
- TCP : consommation du tampon après déchiffrement GCM, traitement des trames concaténées/fragmentées, longueur bornée, retour non nul de 4 octets et vérification de la réponse de session.
- Tuya 3.5 : 6699/9966, AES-128-GCM, AAD 14 octets, HMAC-SHA256, nonces de session ; vecteurs indépendants vérifiés en Python. DPS 61 unitaire, index de zone 1 à 20, Base64. Les 20 zones physiques sont le périmètre du boîtier testé. Les nonces sont générés aléatoirement.
- Envoi initial : chaque zone doit être initialisée (y compris noir), seuil zéro ne renvoie pas les valeurs identiques. Cache invalidé après erreur de protocole. Cadence prudente : 250 ms minimum entre commandes CONTROL_NEW (maximum 4/s hors négociation et heartbeat), budget de 3 par cycle, 500 ms minimum entre cycles, défaut 2 FPS cible, pas 2 FPS multizone garantis. Calibration un seul passage par activation, orientation cohérente. La fluidité reste à mesurer ; commandes envoyées ne signifient pas commandes confirmées.
- Connexion : séparation du test de connexion et de la mise sous tension ; ne pas activer automatiquement lors d'un test de connexion depuis un réglage non enregistré. Désactivation auto : pas d'envoi continu. Arrêt de l'ancien pilote avant remplacement ; fermeture du socket lors de l'annulation.
- Configuration : clé exacte non tronquée, stockage dans données privées de l'application TV, pas dans le JSON d'état ; clé enregistrée en clair dans le fichier privé (pas un coffre chiffré). Conservation de la configuration LSC pour les anciens clients ne transmettant pas cette section ; schémas et types régénérés ; restauration de la directive de capture d'origine attendue par le workflow. LSC désactivé et identifiants vides à la livraison. Aucune adresse personnelle, mot de passe, clé réelle ni fichier lsc.json inclus.
- GitHub Actions : branche test-lsc uniquement, contenus en lecture seule, sans publication de release. Vérification des types, tests protocole, compilation API 6, tests C# et contrats JSON avant réutilisation du packaging amont. L'artefact s'appelle tv-package. Ne pas créer de tag ni fusionner vers main tant que les tests TV sont incomplets.

## Dépendances et compatibilité
.NET SDK 8 pour la compilation, cible tizen60 / API 6 (surface netcoreapp3.1 dans ServiceCheck), Tizen.NET.Sdk 1.1.9, Google.FlatBuffers 25.2.10 ; Node.js 24 et npm, Preact/Vite/TypeScript selon les fichiers de verrouillage d'origine. Aucune nouvelle dépendance NuGet. AesGcm appartient à la surface .NET ciblée ; sa disponibilité effective sur le runtime Samsung n'a pas été démontrée. Le packageur Tizen officiel est récupéré par le workflow amont avec contrôle SHA256. Un WGT généré par CI doit encore être resigné pour le DUID du téléviseur (voir docs/INSTALL.md).

## Tests exécutés localement
- 72 tests JavaScript du protocole : 72 réussis (2 spécifiques LSC ajoutés).
- 20 schémas JSON : validation de métaschémas ; commandes LSC et exemple de limite de 20 segments vérifiés. Six workflows YAML syntaxiquement lisibles.
- Génération des types TypeScript, contrôle de cohérence des versions, syntaxe bash du packageur, vecteurs cryptographiques AES-GCM et clé de session comparés avec Python cryptography.
- Comparaison intégrale de la base et des sources : aucun fichier supprimé ; recherche de données personnelles connues, clés PEM et fichiers de secrets : aucun résultat.
- Les tests C# additionnels (vecteurs, TCP concaténé/fragmenté, retour non nul, tag falsifié, clé exacte, état sans secret) sont écrits mais non exécutés ici. La compilation C# et le packaging Tizen n'ont pas été lancés : SDK absents. npm ci hors ligne bloqué par une dépendance non mise en cache ; typage TS complet, build UI et test AJV via Node réservés au workflow. Aucune validation runtime TV ni confirmation de débit/latence, modes LSC, orientation couleurs, interactions cloud ou reprise de veille. Les vues ESP32/HyperHDR ont été modifiées par Gemini : non-régression UI à vérifier sur la TV.

## Installation TEST / retour arrière
1. Créer une branche isolée test-lsc dans le fork du projet, depuis la référence 1.6.0, sans toucher main. Décompresser ce ZIP (racine du dépôt, y compris .github), importer/committer les fichiers sur cette branche. Ne pas coller de clé, IP réelle ni mot de passe dans le dépôt. 
2. Autoriser les Actions du fork si nécessaire. Sur le push de test-lsc, ouvrir Actions > Tizen LSC TEST. Si checks est rouge, ne pas installer et récupérer le journal de l'étape en échec.
3. Si checks et package sont verts, télécharger l'artefact tv-package contenant ambilight-tv-v1.6.0.wgt et les sommes SHA256. Le signer pour la TV avec la méthode d'installation Samsung appropriée. Le workflow ne publie pas de release.
4. Sur la TV : Outputs > LSC / Tuya 3.5, entrer l'IP locale, le Device ID et la clé locale directement dans l'interface, pas sur GitHub. Tester la connexion, les couleurs puis activer Auto TV. Désactiver les sorties non utilisées si souhaité. Vérifier la réaction des 20 zones, une source HDMI et l'application TV, la reprise après veille et dix minutes de fonctionnement. Ne laisser aucun script Termux concurrent.
5. Le TEST n'est pas validé matériellement avant ces essais. En cas d'échec, désactiver la sortie LSC, réinstaller l'ancien WGT connu (signature adaptée) ou reconstruire l'archive originale 1.6.0 restée intacte ; la version réellement testée auparavant était 1.4.2. Ne pas confondre les deux. Ne jamais fusionner test-lsc sur main sans validation.
