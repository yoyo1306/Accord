# Changelog

## 2.3.3 — 2026-12-14

### Correctifs
- **Renommage complet des périphériques Bluetooth / Bluetooth LE** (`Xbox Wireless Controller`, `Libz`, etc.) : mise à jour de `Name`, `FriendlyName` et `LEName` (`REG_BINARY` UTF-8) sous `HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices\<MAC>` (avec sauvegarde/restauration), pour que le nouveau nom s'affiche aussi dans le volet **Bluetooth** de Windows 11 et dans **Périphériques et imprimantes**.
- Synchronisation automatique des appareils Bluetooth déjà renommés lors de l'installation de la mise à jour (`--repair-containers`).

## 2.3.2 — 2026-12-14

### Correctifs
- **Type PnP `DEVPKEY_DeviceContainer_FriendlyName`** : correction du type registre PnP (`0xFFFF0012` = `0xFFFF0000 | DEVPROP_TYPE_STRING` au lieu de `0x00120000`), évitant l'erreur `0x80070057` de `DevGetObjects` après renommage d'un périphérique.
- **Réparation automatique à l'installation** : `Accord.Admin.exe --repair-containers` convertit automatiquement toute entrée `0x00120000` existante en `0xFFFF0012` lors de la mise à jour.

## 2.3.1 — 2026-12-14

### Correctifs
- **Renommage des conteneurs matériels protégés `SYSTEM`** (`DeviceContainerService`) : utilisation de `RegCreateKeyExW` avec `REG_OPTION_BACKUP_RESTORE` (`SeBackupPrivilege` + `SeRestorePrivilege`) au lieu d'une ouverture `ReadPermissions` standard, corrigeant l'erreur `Requested registry access is not allowed` sur `DeviceContainers\...\Properties`.
- **Reprise automatique de la surveillance après mise à jour** : si **Bascule automatique** est activée mais `Accord.Watcher.exe` a été arrêté par l'installateur lors d'une mise à jour, Accord le relance automatiquement au démarrage.

## 2.3.0 — 2026-12-14

### Nouveautés
- **Nouvel onglet « Périphériques » (Périphériques et imprimantes / Bluetooth et appareils)** :
  - Liste directement tous les conteneurs matériels Windows via `cfgmgr32.dll` (`DevGetObjects`) : claviers (`Berserker`, `Libz`), écrans (`Generic Monitor`), manettes (`Xbox Wireless Controller`), souris, lecteurs de cartes USB, hubs, etc.
  - Renommage natif (`DEVPKEY_DeviceContainer_FriendlyName` + `Enum\...\FriendlyName`) via `Accord.Admin` **sans coupure audio**, avec sauvegarde automatique du nom d'origine (`Accord.devices.backup.json`) et restauration en un clic.

## 2.2.0 — 2026-12-14

### Nouveautés
- **Profils de bascule dynamiques et ordre de priorité personnalisable** :
  - Ajout, modification, suppression et réordonnancement (**▲ / ▼**) des profils directement dans **Options → Profils et ordre de priorité** (avec tes 4 profils `Quest`, `Pixel Buds`, `Razer` et `Écran` préconfigurés automatiquement).
  - Choix du mode de priorité dans **Options** : **Dernier connecté** (un appareil qui s'allume prend immédiatement la main, repli selon l'ordre de la liste à la déconnexion) ou **Priorité stricte** (l'appareil actif le plus haut dans la liste gagne toujours).
  - 5 méthodes de détection génériques configurables par profil : **Présence audio Windows**, **Bluetooth (nom)**, **Processus actif (`.exe`)**, **Dongle Razer HID** et **Sortie de repli**.
  - Bandeau supérieur **Bascule automatique** généré dynamiquement à partir de tes profils actifs.

## 2.1.0 — 2026-11-30

### Nouveautés
- **Prise en charge du casque VR Oculus / Meta Quest dans la bascule automatique** :
  - Détection fiable des sessions **Quest Link (USB)** et **Air Link** via le cycle de vie de `OculusDash.exe` (évite les faux positifs liés à `Oculus Virtual Audio Device` qui reste toujours `Actif` dans Windows).
  - Bascule automatique de la sortie **et** du micro vers `Oculus Virtual Audio Device` dès la connexion du Quest, avec retour automatique vers le casque suivant ou l'écran dès la fin de session (priorité au démarrage : `Quest > Pixel > Razer > Écran`, dernier casque connecté gagnant en cours de session).
  - Nouveau bouton de profil **Quest** dans le bandeau supérieur (statut en direct + bascule manuelle en un clic) et sélecteurs optionnels **Quest (VR) — Sortie / Micro** dans le tiroir **Options**.

## 2.0.2 — 2026-11-25

### Correctifs
- **Résolution fiable des sorties HDMI/DisplayPort NVIDIA (`Philips Evnia`)** :
  - Priorisation stricte des périphériques **actifs** (`DeviceState = 1`) et du chemin matériel spécifique **`Wave`** (ex. `wave08`) avant le chemin parent **`Hw`** partagé par toutes les sorties du GPU (évite de restaurer un ancien périphérique fantôme `State = 4` après régénération du GUID Windows/NVIDIA).
  - **Auto-cicatrisation du GUID** : lors de la restauration au démarrage (`Accord.Admin`) et de la surveillance en direct (`Accord.Watcher`), toute bascule de GUID sur le même `Wave` met automatiquement à jour `Accord.backup.txt`, répare le nom dans `mmsys.cpl` sous 2 secondes et déduplique les anciennes entrées.
  - L'interface reconnaît désormais la sauvegarde par `(Flow, Id)` ou `(Flow, Wave)` afin d'éviter la perte apparente du badge « Sauvé » et l'accumulation de doublons.

## 2.0.1 — 2026-11-23

### Correctifs
- **Migration automatique de la tâche planifiée `AccordRestauration`** : l'installateur Inno Setup met désormais automatiquement à jour toute ancienne tâche v1.x pointant vers `Start-RestoreAudioNames.vbs` / `wscript.exe` vers le binaire natif `Accord.Admin.exe --restore-boot --data-dir "%ProgramData%\Accord"` (et la supprime proprement à la désinstallation).
- **Détection des tâches héritées dans l'UI** : `ScheduledTaskManager` n'affiche plus « Restaurer au démarrage » comme activé si la tâche pointe encore vers l'ancien script VBS, et signale dans la barre d'état qu'une migration est nécessaire en mode portable.

## 2.0.0 — 2026-11-21

### Réécriture complète Windows 11 (.NET 10 / WinUI 3)
- **0 prérequis sur PC vierge** : réécriture intégrale en C# / .NET 10 (`net10.0-windows10.0.19041.0`, `win-x64`, `self-contained`, `WindowsAppSDKSelfContained=true`), éliminant tous les anciens scripts PowerShell, lanceurs VBS et modules externes (archivés dans `legacy/`).
- **Architecture modulaire à runtime partagé** : séparation `Accord.Core`, `Accord.App` (WinUI 3), `Accord.Watcher` (surveillance arrière-plan) et `Accord.Admin` (élévation ponctuelle registre / `Audiosrv` / tâche planifiée) partageant le même dossier `publish/` sans dupliquer le runtime.
- **Interface Windows 11 (WinUI 3)** : fond **Mica**, barre de titre personnalisée avec zones `Passthrough`, accent système Windows 11, bascule **Clair / Sombre** mémorisée, vue unifiée (bandeau Bascule en direct + onglets Lecture/Enregistrement + inspecteur d'édition), tiroir **Options** coulissant et instance unique avec mise au premier plan.
- **Sécurité & installation `Program Files`** : UI lancée en utilisateur standard, élévation UAC ponctuelle via Named Pipe (`AuthenticatedUserSid` ReadWrite) avec repli fichier, gestion transparente du stockage portable vs `%ProgramData%\Accord\` via `AppPaths`.
- **Profils configurables & forçage rapide** : conservation à 100 % de la détection matérielle Pixel Buds (Bluetooth), Razer BlackShark V3 Pro (dongle HID 2,4 GHz) et Philips Evnia, avec possibilité de forcer un profil en un clic ou de personnaliser les cibles dans Options.
- **Installateur Windows 11 (Inno Setup 6)** : script `installer/Accord.iss` (`lzma2/ultra64`, `WizardStyle=modern dynamic`, français), raccourci directement à la racine du Menu Démarrer sans sous-dossier ni lien « Désinstaller », arrêt automatique des instances en cours, permissions `users-modify` sur `%ProgramData%\Accord`, raccourci Bureau et ajout au `PATH` optionnels.

## 1.2.1 (Archive `legacy/`)
- Interface WinForms `.NET Framework 4` (`Accord.exe`), watcher séparé (`Bascule\Accord.exe`) et scripts PowerShell/VBS (`AutoAudioSwitch.ps1`, `Restore-AudioNames.ps1`).
