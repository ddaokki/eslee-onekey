# Discord 음성 상태 API 계약

## 호출

```http
GET /api/voice-status HTTP/1.1
Host: <DISCORD_BOT_API_HOST>
Authorization: Bearer <ONEKEY_API_TOKEN>
Accept: application/json
```

OneKey 설정에는 배포 호스트의 HTTPS 기본 URL을 넣습니다. 앱은 기본 URL에 `/api/voice-status`를 붙입니다. 토큰은 UI에서 입력하지만 DPAPI 저장소에만 기록됩니다.

## 응답

성공:

```json
{
  "in_voice": true,
  "guild_id": "<OPTIONAL_GUILD_ID>",
  "channel_id": "<OPTIONAL_CHANNEL_ID>"
}
```

`guild_id`와 `channel_id`는 진단용 선택 필드이며 OneKey 판단에는 사용하지 않습니다.

| HTTP | 의미 | OneKey 동작 |
|---|---|---|
| 200 + `in_voice=true` | 대상 사용자가 음성 채널에 있음 | `RestorePending`, 헤드셋 유지 |
| 200 + `in_voice=false` | 음성 채널에 없음 | 안전 조건 확인 후 복원 |
| 401/403 | 토큰 불일치 또는 권한 거부 | 오류 표시, 헤드셋 유지, 재시도 |
| 503 | Discord 클라이언트 캐시 준비 전 | 헤드셋 유지, 재시도 |
| 기타/타임아웃/잘못된 JSON | 일시적 API 실패 | 헤드셋 유지, 재시도 |

호출 타임아웃은 5초입니다. 응답 본문에 `in_voice` 불리언이 없으면 실패로 처리합니다.

## 봇 환경 변수

Discord 봇 배포 환경에서만 다음 값을 비밀/환경 변수로 설정합니다.

```text
ONEKEY_DISCORD_USER_ID=<TARGET_USER_ID>
ONEKEY_API_TOKEN=<LONG_RANDOM_SECRET>
PORT=<PLATFORM_ASSIGNED_PORT>
```

실제 값은 저장소, 문서, 스크린샷, 로그에 복사하지 않습니다. OneKey와 봇에 같은 토큰을 안전한 경로로 각각 주입합니다.

## 구현 기준

- 봇 저장소 브랜치: `feat/onekey-voice-status-api`
- 봇 API는 같은 프로세스의 `aiohttp` 서버로 실행됩니다.
- Discord REST 조회 없이 `guild.voice_states` 캐시를 사용합니다.
- 대상 사용자와 봇이 공유하는 길드만 검사하며 DM은 대상이 아닙니다.
- `/health`는 인증 없이 프로세스/Discord 준비 상태를 반환합니다.

# 위젯 보드 연동 계약 (eslee OneKey board link v1)

robo-briefing 위젯 보드가 OneKey의 바탕화면 버튼 창(자동화 버튼, 오디오 버튼)을 카드로 보여 주고 실제 동작을 OneKey에 맡길 때 쓰는 로컬 계약입니다. 구현은 `Eslee.OneKey.Core/BoardLinkProtocol.cs`(해석·직렬화)와 `Eslee.OneKey.Infrastructure.Windows/BoardLinkServer.cs`(파이프)입니다.

## 연결

- 파이프: `\\.\pipe\eslee.OneKey.Board.v1.<Environment.UserName>` (Node: `os.userInfo().username`). 사용자 이름은 바꾸지 않고 그대로 붙입니다.
- OneKey가 서버입니다. `PipeOptions.CurrentUserOnly | Asynchronous`, 바이트 모드, 인스턴스 1개라서 한 번에 한 클라이언트만 받고, 앞 클라이언트가 끊어지면 다음 연결을 받습니다.
- 서버는 OneKey 초기화(설정, 런타임, 버튼 창)가 끝난 뒤 열리고 종료할 때 닫힙니다. 초기화에 실패하면 열리지 않습니다.
- UTF-8(BOM 없음) NDJSON입니다. 한 줄에 JSON 객체 하나이고 줄 끝은 `\n`(`\r\n`도 허용)입니다. 한 줄이 64 KB(65,536바이트)를 넘으면 응답 없이 연결을 끊습니다.

## 요청과 응답

요청: `{"v":1,"id":<int>,"type":"<type>", ...인자}`. 요청은 받는 순서대로 바로 처리를 시작하므로 오래 걸리는 동작이 상태 조회를 막지 않으며, 응답 순서는 요청 순서와 다를 수 있습니다. `id`로 짝지으세요.

| type | 인자 | result |
|---|---|---|
| `hello` | 없음 | `{ "app": "eslee OneKey", "version": "v1.2.3", "protocol": 1 }` |
| `getState` | 없음 | `State` (기본 출력 장치를 다시 읽은 뒤의 값) |
| `runRule` | `ruleId`: GUID 문자열 | `{ "ok", "message" }` |
| `setLaunchChoice` | `choiceId`: `^[a-z0-9-]{1,32}$`에 맞는 문자열 | `{}` |
| `otherAccountSignIn` | 없음 | `{ "ok", "message" }` |
| `setAudio` | `headset`: bool | `{ "ok", "message" }` |
| `openVolumeMixer` | 없음 | `{ "ok", "message" }` |
| `setAutoSwitch` | `enabled`: bool | `{ "ok": true }` |
| `setHosted` | `hosted`: bool | `{ "ok": true }` |
| `openApp` | 없음 | `{ "ok": true }` |

- 성공 응답: `{"v":1,"id":<같은 id>,"ok":true,"result":{...}}`
- 실패 응답: `{"v":1,"id":<같은 id 또는 null>,"ok":false,"error":"<한국어 문구>"}`
  - 모르는 `type`: `알 수 없는 요청입니다.`
  - `v`가 1이 아니거나, `id`가 정수가 아니거나, 인자 형식이 틀림: `요청 형식이 올바르지 않습니다.` (`id`를 읽을 수 있으면 그 값, 아니면 `null`)
  - 처리 중 예외: `요청을 처리하지 못했습니다.`
  - `setLaunchChoice`의 id가 목록에 없음: `실행 선택지를 찾지 못했습니다.`
- `{ ok, message }`의 `message`는 `ok:true`면 보통 `null`이고(`otherAccountSignIn`은 성공 문구가 있음), `ok:false`면 바탕화면 버튼 창 상태 줄에 뜨는 것과 같은 문구입니다.
  - `runRule`: `자동화가 준비되지 않았습니다.`, `자동화가 일시정지 상태입니다.`, `켜 둔 자동화를 찾지 못했습니다.`(모르거나 꺼 둔 규칙), 또는 실행 예외 문구.
  - `setAudio`: `앱 설정에서 {스피커|헤드셋} 장치를 먼저 고르세요.`, `{이름} 장치가 연결되어 있지 않습니다.`, `{이름}(으)로 바꾸지 못했습니다.` 원격 호출은 장치가 비어 있어도 설정 창을 열지 않습니다.
  - `openVolumeMixer`: `볼륨 믹서를 열지 못했습니다.`
- `setHosted true`는 실행 중에만 OneKey 자체 버튼 창 두 개를 닫습니다. 저장된 `ShowQuickButtons`와 트레이 체크 표시는 바꾸지 않습니다. `setHosted false`를 보내거나 연결이 끊어지면 설정대로 창을 다시 띄웁니다.

- `setLaunchChoice`는 선택을 설정 파일에 저장합니다. 성공 응답 뒤 변경된 상태를 푸시하며 다음 규칙 실행부터 선택을 적용합니다.

## 상태 푸시

`{"v":1,"type":"state","state":State}` (`id` 없음). 연결된 클라이언트에게 마지막으로 보낸 상태와 다를 때만 보내고, 250ms에 최대 한 번이며 그 사이 바뀐 것은 마지막 상태 하나로 모읍니다. 연결 직후에는 푸시하지 않으니 `getState`로 첫 상태를 받으세요. 상태 변화(자동화 상태, 일시정지, 상태 줄 문구, 오디오 전환, 자동 전환, 설정 저장, 규칙 켜기/끄기, `setHosted`)가 생길 때 보내고, 연결된 동안 5초마다 기본 출력 장치를 다시 읽어 OneKey 밖에서 바뀐 장치도 반영합니다.

```json
{
  "ready": true,
  "paused": false,
  "rules": [{ "id": "6f0c3c1e-2b1d-4c55-9a39-0d4c5b7e9a11", "name": "아섭", "hotkey": "Ctrl + Alt + V", "usesLaunchChoices": true }],
  "launchChoices": [{ "id": "a", "name": "선택 A" }],
  "selectedLaunchChoiceId": "a",
  "status": { "text": "아섭 · 대상 프로세스 실행 중", "isError": false },
  "audio": { "headset": true, "autoSwitch": true, "speakerConfigured": true, "headsetConfigured": true },
  "hosted": true
}
```

- `ready`: 자동화 런타임이 준비됨. 켜 둔 규칙이 없거나 초기화에 실패하면 false입니다.
- `rules`: 저장된 규칙 중 켜 둔 것만, 버튼 창과 같은 순서입니다.
- `rules[].usesLaunchChoices`는 현재 선택을 따르는 규칙에서 `true`입니다.
- `launchChoices`는 최대 8개이며 각 항목에는 `id`와 `name`만 있습니다. id는 `^[a-z0-9-]{1,32}$`에 맞고 이름은 1~40자입니다. `selectedLaunchChoiceId`는 이 목록의 id 또는 `null`입니다.
- 프로토콜 버전은 1입니다. 이전 서버에서는 선택지 필드가 생략되며 이전 클라이언트는 추가 필드를 무시할 수 있습니다.
- `status.text`: 버튼 창 상태 줄과 같은 문구이며 비어 있으면 `null`입니다.
- `audio.headset`: 현재 기본 출력이 헤드셋이면 true, 스피커면 false, 둘 다 아니거나 읽지 못하면 `null`입니다. 헤드셋을 따로 고르지 않았으면 규칙의 대상 출력 장치를 헤드셋으로 봅니다.
- 문자열은 JSON 표준 이스케이프(`\uXXXX`)로 올 수 있습니다.

