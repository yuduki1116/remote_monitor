VMonitor v3 (USB直結 AOA + DXGI + H.264 + 仮想ディスプレイドライバー同梱)
TCP/UDP/adbは通信に使いません。PCとタブレットをUSBで直接つなぎます。

[Actions]
1. このフォルダをGitHubにpush → Artifacts「VMonitor_v3_windows」をDL

[初回セットアップ]
1. タブレットにAPKを入れる (vmonitor.apk。「Androidアプリをインストール」はadbを使うので、手でコピーしてインストールでもOK)
2. VMonitor.exe →「仮想ディスプレイドライバーをインストール」(管理者) →「モニター一覧を更新」
3. タブレットをUSB接続 →「Zadigを起動」→ Options > List All Devices
   a) タブレット本体(USBデバッグ有効時のADB Interface等)を選び Driver を WinUSB にして Install
   b) 「開始」を一度押す → タブレットがアクセサリーモードになる
      → Zadigで「Android Accessory Interface」(18D1:2D00)を選び WinUSB を Install
4. 「開始」 (初回だけタブレットに「VMonitorを開きますか?」と出るので「常に」を選ぶ)

ffmpegが失敗した場合は vmonitor.log を見てください。
