# 수정판 scrcpy 패치

`call-uplink.patch`는 [scrcpy](https://github.com/Genymobile/scrcpy)의 PR [#7004](https://github.com/Genymobile/scrcpy/pull/7004) 소스를 고치는 패치다. 고친 내용: 일반 전화 통화 중에 PC 마이크 소리를 통화 송신에도 넣는다(`CallUplinkInjector` 추가, `AudioInjector` 수정).

scrcpy는 Copyright (C) 2018 Genymobile, Copyright (C) 2018-2026 Romain Vimont이며 Apache License 2.0으로 배포된다. 원문은 [LICENSE-scrcpy.txt](LICENSE-scrcpy.txt)에 있다. 이 패치를 적용해 만든 scrcpy는 이 저장소의 릴리스에 포함하지 않는다.
