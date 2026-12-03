# transient-input-lab — saklanmayan istek alanları (`transientInput`, vnext#1237)

## Neyi denetliyor

**Tek iddia:** Bir transition'ın `transientInput` ile bildirdiği istek alanları (parola, OTP, PIN) o hop'ta
transition mapping'i ve onExecute task'larının **input** mapping'i tarafından okunur, aşağı akışa gönderilir ve
**hiçbir yerde saklanmaz**: instance verisi, transition kaydı, task journal'ı, incident, job/outbox, Redis, host
logları ve span'ler. Runtime sözleşmesi: vnext `docs/runtime/transient-input.md`.

| Test | Ne gösterir |
|---|---|
| `Start_ReadsTheDeclaredSecret_StoresOnlyThatItArrived_AndRunsSyncForAnAsyncCaller` | Start transition'ı `startSecret` bildirir; start mapping değeri okur, yalnızca geldiğini ve uzunluğunu saklar; ham gövdeden de çıkmıştır; `sync=false` isteyen istemci 200 alır (her zaman senkron) |
| `Login_ReadsBothFields_SendsThemDownstream_AndStoresNone` | `login` `password` ve `device.pin` bildirir. Mapping ikisini de okur, gördüğü payload'da yoktur (`device.model` kalır); task 1 değerleri MockLab `api/dml/echo`'ya gönderir ve echo geri döner; task 2'nin mapping'i yoktur, yanıtı (echo) instance verisine **merge edilmez**; zincirdeki otomatik hop (`after-login`) yeni bir hop'tur: `count:0;raw:False` |
| `AMalformedDeclaredField_IsRefusedBeforeTheSchema_AndNothingMoves` (6 durum) | String olmayan değer → 400 `Transition:100026`; farklı yazım, tekrar, dizi içinden erişim → 400 `Transition:100027`; şema koşmadan reddedilir, yanıt değeri içermez, instance yerinde kalır |
| `AFailingInputMapping_FaultsWithAWithheldIncident_AndRetryNeedsTheValueAgain` | Input mapping değeri mesajında taşıyan bir `FormatException` atar → instance Faulted, incident mesajı `[withheld: transient input hop]`; değer gönderilmeden yapılan retry yine fault eder (değer saklanmadı); değer yeniden gönderilen retry geçer |
| `ALoginSentToTheParent_IsProxiedToTheChild_RunsSync_AndNeitherStoresIt` | `transient-input-lab-parent` çocuğu SubFlow olarak çalıştırır; parent'a gönderilen `login` (`sync=false`) aktif çocuğa proxy'lenir, leaf kabul eder, ham gövdeyi temizler; ne parent ne çocuk değeri saklar |

Her gizli değer `TI-SECRET-` ile, saklanması **beklenen** her değer `TI-VISIBLE-` ile başlar. Testler istemcinin
görebildiği her şeyi (instance, data fonksiyonu, transition geçmişi, incident geçmişi, task geçmişi) tarar; tam
tarama koşu sonrasında `core/Workflows/transient-input-lab/scan-transient-canaries.sh` ile yapılır: veritabanının her
tablosunun her satırı metin olarak (tablo başına bir `row::text LIKE` sorgusu), her Redis anahtarı ve değeri, host log
dosyaları, OpenObserve (`vnext` stream'i, loglar ve trace'ler; pencere `OO_WINDOW_MINUTES`, tür başına en çok
`OO_MAX_ROWS` satır — sınıra ulaşan tarama kısmi sayılır ve koşuyu düşürür). `TI-VISIBLE-` taramanın pozitif kontrolüdür.

## Bileşenler

| Bileşen | Not |
|---|---|
| `core/Workflows/transient-input-lab/` | İki akış `build-transient-input-lab.py` ile `src/*.csx`'ten üretilir (`code` alanı base64) |
| `core/Schemas/transient-input-lab/` | `ti-lab-start`, `ti-lab-login` (transition şemaları; `transientInput` bir şema ister) |
| `core/Tasks/transient-input-lab/` | `ti-echo` (`API_BASEURL` mapping'de çözülür), `ti-echo-direct` (mapping'siz task için sabit `http://localhost:3001`) |

## Bağımlılık

- Yalnız core; `transientInput` destekleyen bir runtime (vnext#1237 dalı ve sonrası). Eski runtime alanı yok sayar ve
  değerleri saklar — bu suite orada kırmızıdır, bilinçli olarak.
- MockLab `declarative-mapping-lab-collection` (`POST api/dml/echo`), `localhost:3001`.

## Dikkat noktaları

- Otomatik transition'lar bir `rule` ister (`TiAlwaysRule`).
- Bileşenler sürüm değişmezdir (publish 409): akış değişirse sürümü artırın.
- `ti-echo-direct` mapping'siz olduğu için URL'si sabittir; MockLab başka bir adresteyse yalnız bu task etkilenir.

## Koşum kaydı

**2026-12-03 — 10/10 (vnext `1237-enhancement-add-non-persisted-sensitive-input-fields-for-transitions`, commit'siz
ağaç, lokal core runtime `http://localhost:4201`, MockLab `localhost:3001`).**

- psql: `transient_input_lab."InstanceIncidents"` iki satır — `Message` = `[withheld: transient input hop]`,
  `StackTrace` = `System.FormatException: [withheld: transient input hop]` / `System.InvalidOperationException: …` +
  script satırlı frame'ler (`TiThrowingMapping.InputHandler … :line 19` / `:line 16`), ikisi de retry sonrası resolved.
- psql: bildiren hop'un task journal satırları `inputResponse`, `Response`, `InvocationResult` =
  `{"withheld":"transientInput"}`; zincirdeki hop'un satırı normal (`chainProbe: count:0;raw:False`).
- İnceleme düzeltmelerinden sonra yeniden derlenen runtime'da ikinci koşu da 10/10.
- Kanarya taraması (`scan-transient-canaries.sh`, çıkış kodu 0), iki koşudan sonra:

  | Kaynak | `TI-SECRET-` | `TI-VISIBLE-` (pozitif kontrol) |
  |---|---|---|
  | Veritabanı — 25.712 tablonun her satırı metin olarak (tüm akış şemaları, `sys_queues`, outbox, `InstanceJobs`) | 0 | 64 satır (`transient_input_lab` / `_parent` `InstancesData` + `InstanceTransitions`) |
  | Redis — her anahtar ve değer | 0 | 13 |
  | Host log dosyaları (`.vnext-local/domains/core/logs`) | 0 | — (`withheld` satırı: 34) |
  | OpenObserve `vnext` logları (son 30 dk, 2.630 satır) | 0 | — (`withheld`: 24) |
  | OpenObserve `vnext` trace'leri (son 30 dk, 8.215 span) | 0 | — (`withheld`: 17) |

  Tek bir `pg_dump` bu kadar akış şemasında kilit tablosunu taşırıyor, şema başına `pg_dump` saatler sürüyor; tarama
  bu yüzden tablo başına bir `row::text LIKE` sorgusu çalıştırır (`\gexec`, autocommit, 23 sn).
- Tarama sıkılaştırıldıktan sonra (taranan tablo sayısı `pg_tables` ile eşit olmalı ve sorgu hatası olmamalı; boş Redis
  dökümü, log dosyası olmaması ya da OpenObserve'ün 0 satır dönmesi koşuyu düşürür, ulaşılamayan kaynak yalnız
  `SKIP_LOGS=1` / `SKIP_OO=1` ile atlanır) yeniden koşuldu: aynı sonuç, `TI-SECRET-` her kaynakta 0, 25.712/25.712 tablo.
- Tam vnext-example koşusundan sonra son ağaçta bir lab koşusu daha (10/10) ve tarama: veritabanı 26.432 tablo
  `TI-SECRET-` 0 / `TI-VISIBLE-` 128 satır, Redis 0 / 15, host logları 0, OpenObserve logları 0 (51.270 satır).
  OpenObserve trace'leri 200.000 satır sınırına ulaştı (pencere tam koşunun span'lerini de içeriyordu), yani bu son
  koşunun trace taraması kısmidir; eksiksiz trace taraması yukarıdaki iki koşununkidir (8.215 span, 0). Bu yüzden
  tarama artık sınıra ulaşınca koşuyu düşürür (`OO_MAX_ROWS`).
