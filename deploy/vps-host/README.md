# AI Hub VPS host

1. Windows ev PC-də Hyper-V və Hyper-V PowerShell modulunu aktiv edin. CPU-da AMD-V/Intel VT-x aktiv olmalıdır. Standart Hyper-V NAT switch-i bu VM üçün uyğundur.
2. Təmiz Ubuntu 24.04 Server Cloud AMD64 obrazını rəsmi Ubuntu mənbəyindən alın, imzalı checksum ilə yoxlayın və QEMU ilə ayrıca VHDX yaradın (`qemu-img convert -f qcow2 -O vhdx ubuntu-24.04-server-cloudimg-amd64.img ubuntu-24.04.vhdx`). Mövcud host diskindən istifadə etməyin.
3. Administrator PowerShell-də bu qovluqda `.\New-VpsHost.ps1 -ImageVhd .\ubuntu-24.04.vhdx -SshPublicKey (Get-Content ~\.ssh\id_ed25519.pub -Raw)` icra edin. Skript yalnız `aihub-vps-host` adı və ayrıca VM qovluğu ilə işləyir. VM RAM-ı sabitdir, nested virtualization aktivdir.
4. Yeni VM-də `ssh aihub@<VM-IP>`, sonra `cloud-init status --wait`, `sudo incus network show aihubbr0`, `sudo nft list table inet aihub_vps_guard` və `sudo nft list table bridge aihub_vps_guard` ilə hazırlığı yoxlayın. Ev LAN-ının əlavə CIDR-lərini və routerdə evə yönləndirilən ictimai IPv4 ünvanlarını `blocked_v4` dəstinə daxil edin. `sudo nft -c -f /etc/nftables.conf && sudo systemctl reload nftables` ilə tətbiq edin.
5. Prod station binarisi `https://hub.iso.com.az/downloads/aihub-station-linux-amd64` ünvanından, checksum isə həmin ünvanın `.sha256` variantından yüklənir.
6. Operator tenant-ında platforma admini kimi `POST /api/v1/runners/enrollments` sorğusuna `{"kind":"vps_host","name":"aihub-vps-host"}` göndərin. Birdəfəlik tokeni yeni VM-də root-oxunaqlı fayla yazıb `sudo bash install-station.sh https://hub.iso.com.az TOKEN_FILE` (əvvəlcədən yoxlanmış SHA-256 üçün dörd arqumentli variant da dəstəklənir) işlədin. Quraşdırmanın çap etdiyi `rnr_…` ID-ni qeyd edin, token faylını silin.
7. Prod deploy `StationSha256` dəyərini binaridən özü hesablayır və Runners miqrasiyasını tətbiq edir. Host enroll-dan sonra `Vps.Hosts` altında operator tenant-ını, hostun `RunnerId`-sini və tutumunu, `Vps.PlatformRunnerIds` altında layihənin platforma station-unu, `Vps.Tenants` altında isə müştəri tenant-ının planını yazın. API və Tasks worker-i eyni prosesdə (`AiHub__Roles=Api,Worker`) saxlayın. Runner WebSocket bağlantıları və job secret-ləri prosesin yaddaşındadır. Capacity dəyərlərini ölçülən host resurslarına uyğun yazın və host sisteminə RAM/disk ehtiyatı saxlayın. Platforma station-u tenant layihəsinə aid və operatorun idarəsində olmalıdır.
8. AI Hub → Serverlər → VPS yarat. Test layihəsində guest station onlayn olduqdan sonra start/stop/status və bir əmr, bir fayl oxu/yaz əməliyyatı yoxlayın. Sınaq guest-indən host və başqa guest-ə trafikin bloklandığını təsdiqləyin.

```json
{
  "Vps": {
    "HubUrl": "https://hub.example",
    "StationUrl": "https://downloads.example/aihub-station-linux-amd64",
    "StationSha256": "<64 hex>",
    "PlatformRunnerIds": ["rnr_PLATFORM"],
    "Hosts": [{ "TenantId": "ten_OPERATOR", "RunnerId": "rnr_HOST", "Slots": 2, "Cpus": 3, "MemoryMib": 2560, "DiskGib": 40 }],
    "Sizes": [{ "Id": "small", "Cpus": 1, "MemoryMib": 1024, "DiskGib": 20 }],
    "Tenants": { "ten_CUSTOMER": { "Slots": 1, "Sizes": ["small"] } }
  }
}
```

Guest station Docker işlərini də icra edir. MCP fayl alətləri VPS daxilində mütləq yolları qəbul edir, nisbi yollar isə `/srv/aihub/workspaces/main` qovluğundan hesablanır. Layihənin repo worktree-si platforma station-unda qalır. Guest açılıb station qoşulmazsa host-da `incus console <instance> --show-log` və guest-də cloud-init journal-ını yoxlayın. Bootstrap token 60 dəqiqəlikdir. Vaxtı keçmiş uğursuz VPS-i yalnız boş fixture-dirsə silib yenidən yaradın.
