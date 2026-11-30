---
project: DS_Communication
type: decision
status: accepted
tags: [adr, ipc, uds, transport, tls, mtls, certificate]
updated: 2026-11-30
---

# ADR 0015 — UDS 전송 추가(IPC.Stream)와 TCP 상호 TLS·인증서 회전(3.0.0)

- 날짜: 2026-11-29
- 상태: 승인(적용 완료)
- 관련: [[0013-ipc-stream-named-pipe|ADR 0013]], [[0008-tcp-tls-sslstream|ADR 0008]], [[0009-rudp-tls-dtls|ADR 0009]], [[../03-Reference/Public-API|Public-API]], [[../03-Reference/Packages|Packages]], [[../01-Overview/Feature-Spec|Feature-Spec]]

## 배경

COM-F04·COM-F07(L 기능 감사) 요구가 들어왔다: (1) Unix domain socket IPC 전송 — ADR 0013이 "필요 시 추후 전송으로 추가"로 남긴 간극이고, Unix Named Pipe의 이름당 활성 서버 1개 제약이 실사용(게이트웨이↔게임 서버 다중 연결)을 막는다. (2) 상호 TLS·인증서 회전 — 2.9.4 TCP 서버는 `clientCertificateRequired: false`를 하드코딩해 클라이언트 인증서를 아예 요청하지 않고(`TcpListener.cs`), 런타임 인증서 교체 API가 없어 만료 시 재기동이 필요하다.

두 요구 모두 **공개 표면 추가**이고, IPC 패키지는 아직 nuget.org에 게시되지 않은 상태(ADR 0013 이후 `ipc/v*` 태그만 준비)라 버전을 3.0.0으로 올린다. 좌표사(오케스트레이터) 사전 결정: **IPC 패키지는 이번에도 게시하지 않는다**(nuget.org 키 스코프 이슈, 별도 처리).

## 결정

### A. UDS — 기존 `Communication.IPC.Stream` 패키지 안에 추가 (신규 패키지 없음)

1. **패키지 분리하지 않는다.** UDS는 `IByteChannel`만 만들면 되는 전송이라 Shared 의존이 같고, 별도 패키지는 표면만 늘린다. `Communication.IPC.Stream`의 전송이 둘(Named Pipe·UDS)이 되므로 XML 문서 요약("Named-pipe transport options")과 Packages.md 역할 설명을 갱신했다.
2. **옵션 타입을 복제하지 않는다.** 이미 있는 `IpcTransportOptions`(`ConnectTimeout`·`MaxConnections`)를 그대로 쓴다. 서버 보안 노브는 성격이 달라 `UdsListenerOptions`(소켓 퍼미션·피어 UID)로 따로 둔다.
3. **경로 규칙은 fail-closed.** NUL·제어문자·빈 문자열 거부, 인코딩 길이 상한(Linux 107·Windows 103·macOS 103바이트) 강제. **기존 소켓 파일을 자동 삭제하지 않는다** — 자동 삭제는 살아 있는 다른 서버의 소켓을 지워 하이재킹 경로를 만든다. 이미 존재하면 `Start`가 `InvalidOperationException`으로 실패하고, 정상 `Stop`만 자기가 만든 파일을 지운다.
4. **권한은 `chmod` 후 기동.** `Bind` 직후 `SocketFilePermissions`(기본 `0x180` = 0600)를 적용하고 실패하면 리스너를 만들지 않는다(기본 퍼미스로 서비스하는 것보다 실패가 낫다). Windows AF_UNIX 소켓 파일에는 퍼미션 비트가 없으므로 이 단계는 무시된다(경로 전송 자체는 Windows에서도 지원).
5. **피어 자격 증명은 플랫폼 한정 옵션.** Linux `SO_PEERCRED`·macOS `getpeereid`로 피어 UID를 읽어 `RequiredPeerUserId`와 비교, 불일치 연결은 `Accepted` 전에 닫고 `reason=peer_credentials`로 계상한다. Windows는 경로 기반 UDS를 지원하지만 커널에 UID가 없어 이 옵션은 지원하지 않는다 — 설정된 채 기동하면 `Start`가 `bind` 전에 `PlatformNotSupportedException`으로 거부한다(fail-closed: 조용히 무시하면 보안이 걸린 줄 아는 오해를 만든다).
6. **계측은 기존 Meter에 합류.** `CommunicationMetrics.TransportIpc` 태그를 그대로 쓰고 새 계기 이름을 만들지 않는다(Named Pipe와 같은 전송 범주).
7. **UDS는 Windows에서도 경로 기반으로 동작한다** — Windows 10 1803+/Server 2019+의 AF_UNIX가 경로 기반 소켓을 지원하므로 `UdsListener`/`UdsConnector`를 쓸 수 있다. 다만 피어 UID·소켓 파일 퍼미션은 그 플랫폼에 없다: `RequiredPeerUserId`를 설정한 `Start`는 `bind` 전에 `PlatformNotSupportedException`으로 거부되고(fail-closed), `SocketFilePermissions`는 적용되지 않는다. 따라서 Windows UDS의 신뢰 경계는 앱 핸드셰이크가 담당하며, same-user ACL이 필요한 Windows 서버는 Named Pipe(`CurrentUserOnly`)가 더 강한 기본값이다.

### B. TCP 상호 TLS·회전 — 새 옵션은 전부 옵트인

1. **`RequireClientCertificate`(기본 `false`)** — 기존 동작(클라이언트 인증서 요청 안 함)을 그대로 둔다. `true`면 클라이언트 인증서 없는 핸드셰이크가 실패하고 연결이 닫힌다. 검증은 `ClientCertificateValidation` 콜백, 없으면 OS 신뢰 저장소·체인·유효기간(TLS 1.3에서는 `SslStream`이 원격 인증서 검증 실패를 연결 실패로 올리지 않을 수 있어, 앱 데이터가 오가지 않음을 테스트로 고정했다).
2. **`ClientCertificates`(기본 `null`)** — 커넥터는 호출마다 옵션을 읽으므로 컬렉션 교체가 곧 클라이언트 인증서 회전이다. **진행 중 연결은 핸드셰이크한 인증서를 유지**하고 다음 `ConnectAsync`부터 새 인증서가 쓰인다. 별도 `RotateCertificate` 메서드를 커넥터에 두지 않는다(YAGNI — 상태가 없다).
3. **`TcpListener.RotateCertificate(X509Certificate)`** — 실행 중 리스너의 인증서를 교체한다. **정책: 신규 연결부터 적용, 기존 연결 유지.** `SslStream`은 핸드셰이크한 인증서를 계속 쓰므로 살아 있는 세션이 끊기지 않고, 구 인증서를 고정(pinning)한 클라이언트는 다음 연결부터 거부된다(의도된 마이그레이션 창 — grace 재연결을 강제하지 않는다. 강제하면 회전이 곧 서비스 중단이 된다). 회전은 개인 키 없음·만료 인증서·미기동 리스너·TLS 미설정 리스너를 거부한다(fail-closed). `Start`에 넘긴 옵션 객체의 `ServerCertificate`도 함께 갱신해, 회전 후 옵션을 읽는 코드가 구 인증서를 보지 않게 한다.
4. **만료 임박 감지 훅** — `CertificateExpiryWarningWindow`(기본 `null` = 꺼짐)가 설정된 경우에만 핸드셰이크 성공 직후·회전 직후 `CertificateExpiringSoon`을 호출한다. 경고 구조체는 지문·만료 시각·남은 시간만 담고 **주체(CN)를 담지 않는다**(개인정보). 훅 예외는 Trace 후 무시한다 — 감지·알림용이지 검증 수단이 아니고, 운영 훅 버그가 핸드셰이크를 깨면 안 된다.
5. **검증 실패 사유 계상** — 검증 콜백 거부를 감싸 `reason=client_certificate`(서버)·`server_certificate`(클라이언트)로 `communication.handshakes.failed`·`communication.connect.rejected`에 남긴다. **2026-11-30 정정**: 서버 `client_certificate`는 콜백 거부뿐 아니라 인증서 부재·OS 기본 검증 거부까지 포함해 `RequireClientCertificate`에서 피어 인증서 때문에 실패한 핸드셰이크 전부에 붙는다 — 리스너가 콜백이 없을 때 플랫폼 기본 판정 규칙(`SslPolicyErrors` 없음 = 수락)을 그대로 대신 물어 Linux(OpenSSL)·Windows(Schannel) 사유가 같아진다. 클라이언트 `server_certificate`는 여전히 `RemoteCertificateValidation` 콜백이 결정한 거부에만 붙고, 그 밖의 기본 검증 거부는 `tls_handshake`(시간 초과면 `timeout`)다. 로그는 지문·`SslPolicyErrors`만 남기고 주체는 남기지 않는다.
6. **RUDP(DTLS)는 범위 밖** — 클라이언트 인증서·회전은 TCP TLS 전용이다. DTLS 1.3·PSK·세션 재개와 함께 v1 범위 밖으로 남긴다(ADR 0009).

### C. 버전·하위호환

1. **3.0.0 메이저 업.** 새 공개 타입·멤버 추가이지만, 2.x에서 IPC.Stream이 게시되지 않았고 TCP 옵션은 전부 옵트인이라 실사용자 관점 동작 변경은 없다. 그래도 "새 전송 표면 + IPC 패키지 게시 전환"을 경계로 메이저를 올려 3.x 계약을 명확히 한다.
2. **마이그레이션 정책**: 2.9.x → 3.0.0에서 **코드 변경 불필요**(옵트인). UDS는 새 타입 사용, mTLS는 `RequireClientCertificate=true`, 회전은 `RotateCertificate` 호출을 추가하는 방식으로만 도입된다. 구버전 피어와의 공존은 기존 TLS 협상(TLS 1.2/1.3 허용 집합)이 그대로 담당하고, 상호 TLS는 양쪽이 옵트인해야 성립한다(한쪽만 켜면 그 연결은 실패 — fail-closed).
3. **IPC 패키지 게시 보류 유지** — 이번 웨이브에서 nuget.org 게시·태그·머지·푸시는 하지 않는다.

## 결과

- 신설: `Source/Communication.IPC.Stream/{UdsPath,UdsPeerCredentials,UdsSocketByteChannel,UdsConnector,UdsListener,UdsListenerOptions}.cs`, `Source/Communication.Network.TCP.Shared/TcpCertificateExpiryWarning.cs`, `Test/Communication.Tests/{UdsTransportTests,TcpMtlsRotationTests}.cs`.
- 갱신: `TcpTlsOptions`·`TlsHandshake`·`TcpListener`·`TcpConnector`, `IpcTransportOptions`(문서 요약), Public-API·Configuration·Observability·Packages·Feature-Spec·README·Changelog, `skills/communication-{ipc-stream,tcp}/`, 버전 3.0.0.
- 무변경(기본값): 기존 TCP·RUDP·Named Pipe·Shared 공개 계약과 동작. 옵트인하지 않은 사용자는 업그레이드만으로 동작이 바뀌지 않는다.
- 남는 간극(수용): Windows UDS는 경로 전송은 지원하지만 피어 UID·파일 퍼미션 보안 노브가 없고(옵션 설정 시 fail-closed 거부), DTLS 클라이언트 인증서·회전 미지원, IPC 패키지 미게시, 인증서 폐기 목록(CRL/OCSP) 온라인 검증은 OS 기본(`CheckCertificateRevocation`)에 위임.
