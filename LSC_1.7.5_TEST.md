# Ambilight LSC 1.7.5 TEST
Base exacte 1.7.4 (17a0447e407d01316e4d979522b3974abc0259bb), dérivée de 1.6.3. Aucun changement de conversion, mapping, saturation ou orientation.
- Reprise TCP : socket unique, temporisation post-handshake avant alimentation, backoff 1,5 à 15 s, cadence de reprise 500/750/1000 ms, retour par paliers 750/500/333/250 ms après écritures stables, protection prolongée après pertes répétées.
- Dernière capture horodatée, pas de FIFO ni d'image périmée (>1,8 s). Cache couleur invalidé après perte et relecture RX avant envoi. Compteurs de session distincts des compteurs historiques; affichage session ouverte sans commande et âge de capture.
- Turbo conservé : coupures de scène existantes, unitaire sans ACK, regroupement exact de 4 zones maximum seulement après 4 ACK CONTROL_NEW distincts et corrélés à des commandes unitaires, repli unitaire définitif pour le worker en cas de perte TCP ou rejet groupé. Pas de hausse expérimentale de fréquence après les coupures signalées. Les modes historiques ne sont pas remappés.
- Tests loopback chiffrés : absence d'ACK, ACK corrélés, rejet, interruption RST et nouvelle couleur après reconnexion; protocole et compilation Tizen. Un write TCP ne prouve pas l'affichage physique; essais réels nécessaires.
- Retour : réinstaller le WGT 1.6.3 avec le réglage de rendu qu'Éric avait validé.
