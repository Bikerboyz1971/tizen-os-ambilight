# 1.7.9 TEST — reprise TCP, base 1.7.8
Base: 41322e1f312a83080772fd65aa73bb9052fa9a68, branche test-lsc-1.7.8.
- Sérialisation des travailleurs LSC, fermeture du socket même pendant la connexion, délai de transition 1 s entre travailleurs. Aucun délai ajouté aux cycles normaux.
- Les erreurs réseau et de session ne déclenchent plus un repli Précis permanent. Un refus explicite d'une commande de couleur groupée conserve le repli de sécurité.
- Temporisation progressive uniquement lors des échecs de connexion; verrouillage de clé maintenu. Retour à cadence normale après négociation; boîte aux lettres à une image conservée.
- Heartbeat: délai de réponse surveillé uniquement si le contrôleur a déjà répondu à ce type de message. Test connexion ne ferme plus une session saine.
- RX borné et traitement de messages déjà en tampon. Le réseau ne bloque pas la capture.
- Moteur des couleurs, calibration, géométrie, lissage et plafond 4 cmd/s inchangés. Aucun nouveau Turbo.
- Tests: TCP simulé (absence ACK, refus explicite, coupure, négociation silencieuse, changement de mode, heartbeat silencieux), tests de capture et calibration existants, compilation Tizen.
Limite: un firmware qui accepte TCP mais n'applique pas réellement ses LEDs sans transmettre d'erreur reste impossible à détecter avec certitude. La correction doit être validée sur le matériel; retour par le WGT 1.7.8.
