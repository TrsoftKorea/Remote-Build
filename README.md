# Remote Build

유니티 에디터의 메뉴 하나로 맥에 출시용 빌드를 맡기고 스토어에 올립니다. 깃허브에 올린 커밋 번호를 ssh로 맥에 보내면, 맥이 그 커밋을 받아 iOS·Android로 빌드하고 TestFlight·Google Play 내부 테스트에 올립니다.

## 설치

Package Manager의 **Add package from git URL**에 아래 주소를 넣습니다.

```text
https://github.com/TrsoftKorea/TrueBase-MacBuild.git
```

새 버전을 받을 때는 Package Manager에서 **Remote Build**를 고르고 **Update**를 누릅니다. 주소 끝에 버전을 붙여 설치했으면 위 주소로 다시 추가합니다.

빌드는 메뉴 **TrueSoft > Remote Build > 빌드**에서, 맥 연결과 키 등록은 **TrueSoft > Remote Build > 설정**에서 합니다. 쓰는 법은 [원격 빌드 가이드](https://base.truesoft.kr/docs/guide/start/mac-build.html)를 참고하세요.

## 업데이트 내역

### 0.1.5

- 콘솔에 맥 연결 값이 없을 때의 안내를 콘솔의 새 등급 이름(소유자·관리자)에 맞춤

### 0.1.4

- 빌드가 끝난 뒤 창의 로그에 결과·크기·걸린 시간 줄이 빠지던 문제 수정

### 0.1.3

- 이름을 「원격 빌드」로 바꿈. 메뉴는 `TrueSoft > Remote Build`, 창과 패키지 이름은 `Remote Build`

### 0.1.2

- 빌드할 깃허브 브랜치를 창에서 고름. 고른 값은 프로젝트마다 따로 기억
- 빌드한 브랜치와 커밋을 창에 표시
- 메뉴를 `TrueSoft > Mac Build` 아래의 `빌드`와 `설정`으로 바꾸고 창·패키지 이름도 `Mac Build`로 맞춤

### 0.1.1

- 창을 「빌드」와 「설정」 탭으로 나눔. 빌드 탭에는 고르는 것과 빌드 시작·결과·로그만 둠
- 맥 연결 상태를 색과 함께 한 줄로 표시하고, 할 일이 있을 때만 설정으로 가는 버튼을 보임
- 빌드에 걸린 시간 표시
- 맥 빌드 토큰을 SSH 키 파일 칸에 잘못 넣으면 알림

### 0.1.0

- TrueBase SDK 0.12.6 의 「맥에서 빌드」 창을 따로 떼어 낸 첫 버전
- 맥 연결 값을 맥 빌드 토큰으로 받음
- 게임 빌드 설정(빌드 함수·Apple 팀), Android 서명·업로드 키 등록
- 게임에 빌드 함수가 없어도 기본 빌드 함수로 빌드, 맥에 없는 유니티 버전은 맥이 설치
- 맥 빌드 명령을 패키지에 담아 창이 맥에 설치
