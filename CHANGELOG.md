# Changelog

All notable changes to the Restate .NET SDK will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.6.3](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.6.2...v0.6.3) (2026-12-26)


### Bug Fixes

* accept signed requests under a path prefix on Lambda ([#256](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/256)) ([0809408](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/08094086e8426c8b83e5dd74415bed505d57eab6))
* answer 401 to an identity token that cannot be read ([#258](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/258)) ([d0323be](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/d0323be5e50e23a199e252625732d5d33cede3a9))
* call a handler without a body when its input is nullable or has a default value ([#284](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/284)) ([9ea300d](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9ea300d2cb25682619cf23e3262ac01abeb43d3f))
* dispose the services of a Lambda function after each attempt ([#275](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/275)) ([78e1531](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/78e1531a93ab0eddb9d21e6dca9afd7dd75373ca))
* end the attempt when the connection to Restate is lost ([#296](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/296)) ([1d8da52](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1d8da5242a1e6b3ec68081997fec8a6908c1c0b4))
* export the span of an attempt when Restate does not trace ([#303](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/303)) ([726597b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/726597b4a81a8a698f88527c065756b0d3a504b3))
* fail an invocation whose input cannot be read ([#255](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/255)) ([8ab2bfa](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/8ab2bfa00faae071857accb0586496353162e02e))
* generate code for a namespace with "@" and for names that differ only in case ([#288](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/288)) ([c5f0f07](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/c5f0f07d0abc359a0389cc73a68e01e548e91b71))
* keep a default request timeout of the app from ending invocations ([#273](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/273)) ([575fe75](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/575fe756a8cbf016368bcd3534975f3f66994c03))
* keep an output cache of the app away from discovery and invocations ([#274](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/274)) ([11b7e49](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/11b7e49243f3bb19e871d35405dd91af97d3fb28))
* let a mock repeat a failed step as its RetryPolicy says ([#280](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/280)) ([36f4b3e](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/36f4b3e4589dc267dd002e4a67e316a209468bec))
* let a mock report a failed call or step when the handler awaits it ([#279](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/279)) ([f645cc0](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/f645cc0fd5b49f020ebee479055db3476f77ae3f))
* let a RetryPolicy without a delay go past 1,024 tries ([#302](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/302)) ([de1a988](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/de1a9883707bfe612664173ac43de92bdd097e20))
* let typed clients work on MockContext without RegisterClient ([#281](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/281)) ([0078b37](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/0078b37b4cf7337bf93e3d9bbf30efb6846e16fb))
* log why a request failed the identity check ([#261](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/261)) ([45eef77](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/45eef77745cfd0bb3f2102fee9f851a6dee2af44))
* log why a step or an invocation fails, and in which handler ([#304](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/304)) ([4810ea4](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/4810ea44f9da30b3c8031e1f03f6813c28fc6b94))
* name the call or attribute that is missing at the start ([#309](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/309)) ([7f6ff41](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7f6ff41beae30111f9e7b46557c687f0ceb3f8fd))
* refuse a control character in an invocation id and a Lambda body that is not base64 ([#262](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/262)) ([ad29926](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/ad299268578eb780b54160f727de6de25e87a215))
* refuse a delay that Restate cannot store ([#270](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/270)) ([ebc1272](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/ebc1272fe759b1f33caf373eb8ec478f7543eefd))
* refuse an address without http and stop connecting after 10 seconds ([#271](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/271)) ([a8b1cc0](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/a8b1cc03bdb598f7aeb006b4f5fc18ee221a9f92))
* refuse an identity key that anybody can sign for ([#260](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/260)) ([0e2850a](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/0e2850a2faa3b1e6723321211e7af8815e8487f8))
* refuse call options and tokens in the place of the request ([#266](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/266)) ([4f1b35a](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/4f1b35a8b907f4192bd0881bbc8435f0a15f57b3))
* report a failed handler also when its error code is a success code ([#268](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/268)) ([e6ef8d1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e6ef8d17e2ba45bb1a5d79c4426213d254cfe026))
* report handlers and names that can never work when you build ([#287](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/287)) ([9ea1a3d](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9ea1a3d056cf70f322a5b793cd2e65dc43e69dfb))
* say how to call a handler without an input when the request is null ([#267](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/267)) ([e676d49](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e676d4979762141daae640ba8b478c46c0833b27))
* say when the connection to Restate was lost, and why ([#306](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/306)) ([c2426d1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/c2426d1085352b4e88990fdd2af5ddab7d2bc8b6))
* say which prepared value of a mock has the wrong type ([#282](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/282)) ([7ac0778](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7ac07788e8b61b1e2de3dab2b455e3f528aace76))
* say why a Lambda function answers 404 to a function URL ([#276](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/276)) ([3934aa4](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/3934aa4cb18d66eec43a9431e2979301bc609b50))
* say why a service has no generated code when the program starts ([#290](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/290)) ([6cee473](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/6cee4738303478544bc5ee3f6917aff61d7a58f3))
* send all calls and steps that a handler starts together ([#292](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/292)) ([c0d4454](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/c0d445402640754eeb0d5cede303282968e5b89a))
* send state changes and awakeable answers before the handler waits ([#293](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/293)) ([7873988](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7873988375840be79a5b6b59a8479e87ca4531a3))
* shorten a long error text that is not from Restate ([#263](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/263)) ([271507d](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/271507d70e6cd047c265dabaa05e40b3f3d64606))
* show a failed step and its exception in the trace ([#307](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/307)) ([08b733f](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/08b733f3b2ef434abddbf3d0064c0b568761cd2d))
* store the results of RunAsync before the invocation suspends ([#294](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/294)) ([ce2fa3e](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/ce2fa3e7f6357224581925df56154892384b9ffd))
* suspend when a step with a RetryPolicy waits for Restate ([#305](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/305)) ([17e0bce](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/17e0bce946c364fe7b06ca44367c23ed073f7f75))
* tell Restate which step has failed ([#308](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/308)) ([b2f8d04](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/b2f8d043cc64cf0a7a1a0d4cc5e3bc987c9a7a8c))
* use the HTTP version of your HttpClient for every request ([#269](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/269)) ([09e3beb](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/09e3beb0dd06a35a714938f3ac6dca654376ad0b))
* use the JSON options for reading, and refuse text after a JSON value ([#286](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/286)) ([81c08f6](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/81c08f6d6c653fc5496f2010743733a56cf7b4a4))
* warn about ignored handlers, durations in days and a second workflow handler ([#289](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/289)) ([0fd1119](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/0fd111931b1f1727fc03644b92b27dae14d789b4))
* write a step to the journal before its code runs ([#295](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/295)) ([7c2364d](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7c2364db593c2492447178cf9e7c3153b44f7307))
* write the type discriminator of polymorphic results ([#285](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/285)) ([32ae03a](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/32ae03aa8608e2d10e7173c57767d78d7e783f5b))

## [0.6.2](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.6.1...v0.6.2) (2026-12-26)


### Bug Fixes

* deliver a result that arrives just as the handler starts to wait for it ([#250](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/250)) ([4de3188](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/4de31888607b8b5545fd1f7b1cc7bc22b9e4cd14))
* suspend waiting handlers at once when the app stops ([#251](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/251)) ([5bb2ee9](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/5bb2ee98a3d6d27217cba9daf781b321b100319e))

## [0.6.1](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.6.0...v0.6.1) (2026-12-26)


### Bug Fixes

* describe what replayed_commands counts ([#240](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/240)) ([393d54b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/393d54bb7dac3a108fb9f843abe0291e446ab590))
* do not report a failure that nobody awaits as an unobserved exception ([#248](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/248)) ([7f87560](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7f875605baedbbf26690ac960fa30ca5db855db5))
* end handlers when an HTTP/1.1 connection is lost silently ([#243](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/243)) ([a0b31f7](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/a0b31f7a0c72aaaf26317b5875586d2575a64bd0))
* keep the JSON options of an app when another assembly has services ([#236](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/236)) ([9369cda](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9369cdab0141edf84d32b40f3a7c7f21da295b11))
* keep the services of every AddRestate call ([#242](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/242)) ([7f63e93](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7f63e93f3ff5005ccc36adaaaac48a86daf3408a))
* refuse a limit key that a header cannot carry ([#241](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/241)) ([1ffbecb](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1ffbecbc7d413d9de4dd33b7cfed8ad84550dd17))
* report a retention that is negative or depends on the language of the build machine ([#237](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/237)) ([26cb2a1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/26cb2a1f9f1d342807e8159eb95e1036525581e4))
* retry a step in AllSettled, Any and WaitAll when it fails with an ordinary exception ([#246](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/246)) ([84ef75f](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/84ef75f0d7aa82adb5e1b85bd5cb00e1784fa615))
* run with Restate.Sdk.Lambda 0.5.0 and older again ([#231](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/231)) ([9299764](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/929976487488864b79de05d97d612cd87631bec1))
* share JSON metadata between clients with default JSON options ([#244](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/244)) ([9423139](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/94231398efb675fc4b221448fedf5a99978c4325))
* store unsigned numbers and char under NativeAOT without a JsonSerializerContext entry ([#238](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/238)) ([34971ae](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/34971ae70f5d8ef30c32796c4f059918bf50045c))
* throw the cancellation from AllSettled, Any and WaitAll ([#247](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/247)) ([dac2c31](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/dac2c31bcf2bd511361f766e553633c205c15ca6))

## [0.6.0](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.5.0...v0.6.0) (2026-12-25)


### ⚠ BREAKING CHANGES

* write concurrent runs in call order through one gate; a Race or Any over a RunAsync can replay to another winner ([#220](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/220))
* stop context operations in catch and finally blocks while an invocation suspends ([#219](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/219))
* await the ValueTask that a Run closure returns; code that awaited the result twice no longer compiles ([#215](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/215))
* give every invocation its own random sequence; let running invocations finish before you replace a service in place ([#210](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/210))
* store the elements of a value tuple; one stored by 0.5.0 stays empty ([#208](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/208))
* store null properties as null ([#207](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/207))
* wait for an ingress call until it ends or its token is cancelled, not for 100 seconds ([#203](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/203))
* start a Lambda function without a serializer attribute; one on your assembly is no longer used ([#189](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/189))

### Features

* await the ValueTask that a Run closure returns; code that awaited the result twice no longer compiles ([#215](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/215)) ([f290cb0](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/f290cb05b227e0312b2ad18c8c75ef619a173f97))
* log a warning at startup when request identity verification is disabled ([#167](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/167)) ([eba8b48](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/eba8b48aaf0d6c1963dd1247ce33a9e58979280f))


### Bug Fixes

* accept signed requests to an endpoint under a path prefix ([#195](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/195)) ([f36228f](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/f36228fff9fabaa3297e2b1f8b00fb0c4e545d9d))
* accept WorkflowRetention and report an invalid value ([#211](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/211)) ([1f9d005](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1f9d0059812edc4d9406f42851bbcf2179800370))
* answer Lambda requests and responses of 64 KiB and more ([#188](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/188)) ([bcef1b8](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/bcef1b85a4db86c88bd6a0ff1b489e40afd7f0dd))
* decode an empty call result as default ([#183](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/183)) ([7e87ec6](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7e87ec6899a00797668cc4eff8e4429c4bff07d6))
* dispose the test harness without waiting for open invocations ([#194](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/194)) ([e928d38](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e928d382fae046a396a03c53fe298020dedf888d))
* do not trust the start message for the size of the journal buffer ([#216](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/216)) ([19ba8f3](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/19ba8f3557772fa61628a51ac2bf14e8d4fff11b))
* drop connections that the network lost silently in RestateHost ([#199](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/199)) ([24c8e01](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/24c8e018aff31b4e63998a5a295246251de9b064))
* find request headers without regard to case ([#214](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/214)) ([6dfad1a](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/6dfad1ad454a9438a3675efb40ae7e49a45f6272))
* give every invocation its own random sequence; let running invocations finish before you replace a service in place ([#210](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/210)) ([1208248](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1208248a793a66719ea55ace920ac81472e5c463))
* journal a terminal failure thrown inside a Run closure ([#185](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/185)) ([08ed456](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/08ed45629388dc10f3ce611008d2392f51a4e536))
* keep invocations through MapRestate alive when they wait or are large ([#196](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/196)) ([5a5e7dc](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/5a5e7dc5f92a52380996d4af614a09e58abc925c))
* keep the path of the ingress address ([#206](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/206)) ([919663c](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/919663c449e48301247f29a055d5adbb868f61ae))
* keep the typed clients of every assembly ([#209](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/209)) ([72700cf](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/72700cf9df39f1d540c29ee89034a0b9ab611ed0))
* let AddHttpClient create a RestateClient ([#205](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/205)) ([5be207c](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/5be207c9a595216ae744ba2f4e8b63ac42849577))
* let the first delivery of an awakeable win on every attempt ([#221](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/221)) ([5f10f4b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/5f10f4bf7e56e6266b85327cd2922fa5786c5c2d))
* measure invocation durations below 5 seconds ([#213](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/213)) ([ead085d](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/ead085d60e6b71d9438d061d3da9ac5ad2648838))
* prefer a delivered result over inputs poisoned by a suspension ([#184](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/184)) ([5c090d8](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/5c090d8bc2893716a6afc34023d87cdb55ab0b6f))
* put the handler's span under the server's attempt ([#217](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/217)) ([07e4779](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/07e4779b5eda28e728e2820072b658c8251f9dbd))
* read an empty ingress answer as null when the result type allows null ([#200](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/200)) ([987b8e8](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/987b8e863e6f7820606677cc32950f8c4901b767))
* refuse an idempotency key that the server would read differently ([#204](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/204)) ([86dee83](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/86dee83bcc1ba695e791af129e7123d831b89594))
* refuse ids and keys that send an ingress request to another handler ([#201](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/201)) ([e388a79](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e388a791b39cb6159cdb6c530904f82363464cc2))
* reject protocol frames whose length prefix exceeds a size limit ([#166](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/166)) ([9c24eb8](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9c24eb82f3db51de84bab50fdd28161d25b1e48e))
* replay a cancel at the point where it arrived ([#218](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/218)) ([9458cdf](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9458cdf5f569bd5803ac36ff3956d7fa961ad8cd))
* report why the server rejected an endpoint under test ([#192](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/192)) ([f78e382](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/f78e3829a57b0c0cf5c54ae612a6a518792f909a))
* resume a suspended invocation when it is cancelled ([#186](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/186)) ([51a6b7b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/51a6b7b6cb7fe6f70f0852ae8887bdfc49c9605e))
* run a Lambda handler named Discover ([#191](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/191)) ([c4e84cf](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/c4e84cf4eda5d69a4501cf8b3d103439f76f2ad8))
* run services in a NativeAOT Lambda function ([#190](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/190)) ([9417099](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/94170990cdb99ffa0fe00bf7d15159413e7100af))
* say that Docker is missing when the test harness cannot reach it ([#193](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/193)) ([37126e2](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/37126e249efb79454f096a8e0d1143a4599144c2))
* send an ingress call without a request body only once ([#202](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/202)) ([009fe47](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/009fe4729cda25ac6ac56333314c08d9b3416159))
* serve the endpoint's echoed error bodies as plain text with nosniff ([#168](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/168)) ([a360b0e](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/a360b0ee1705ca9ef0b6f61dd576164a4da9d1cd))
* silence ASP.NET Core's request log in RestateHost ([#198](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/198)) ([d7794fb](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/d7794fbff43d374e14cd7bac616aa1f43aaa0da9))
* start a Lambda function without a serializer attribute; one on your assembly is no longer used ([#189](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/189)) ([983afe6](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/983afe6a66a2de9737394b6ffba439eae8ba1e5b))
* stop context operations in catch and finally blocks while an invocation suspends ([#219](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/219)) ([c4c2472](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/c4c2472aa141f74fa2b73fad7b77b700fe607753))
* stop refusing Restate's requests under load ([#197](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/197)) ([9a72ccc](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9a72ccc93f8428d77c0cc3952b7152d7319c96d9))
* store null properties as null ([#207](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/207)) ([14a73be](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/14a73beaf1ba5e9c659572bd1807a934333cc773))
* store the elements of a value tuple; one stored by 0.5.0 stays empty ([#208](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/208)) ([13cb7fa](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/13cb7fa8cbe04a2e97add528a5385ec65aa385e3))
* store the SDK's own types under NativeAOT ([#212](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/212)) ([05be49c](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/05be49c8fd4f957f01497f3d0639b3f0340db398))
* wait for an ingress call until it ends or its token is cancelled, not for 100 seconds ([#203](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/203)) ([3f73004](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/3f730042a3b2cb9be5e4294d73460bdfae26b32e))
* write concurrent runs in call order through one gate; a Race or Any over a RunAsync can replay to another winner ([#220](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/220)) ([91fb10b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/91fb10b04fc8c16927181f7afde46f2a27ec37c3))

## [0.5.0](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.4.2...v0.5.0) (2026-10-25)


### Features

* let an awakeable be awaited through the combinators as a durable future ([#154](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/154)) ([23e6041](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/23e6041eb7f99aebea5ffe988c264cc44c21b347))

## [0.4.2](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.4.1...v0.4.2) (2026-10-25)


### Bug Fixes

* decode a durable future's result exactly once under concurrent first awaits ([#148](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/148)) ([0836873](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/08368730ae2d0252c8018d82bce576ffb2244b8f))
* decode a durable future's result once and return the same value on every await ([#147](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/147)) ([d04d679](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/d04d679f263c3701b36394cd49548384830e2b77))
* fail All on the first delivered failure instead of waiting for every input ([#146](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/146)) ([664d320](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/664d320c8208f2054542222e8afe6829953313f5))
* pick combinator winners by delivery order and deserialize only the branch returned ([#137](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/137)) ([6e90441](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/6e904413dc1042c7c7dee5b39239dca03acd0d4b))
* reject null or empty service name, key and handler when building an ingress handle ([#138](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/138)) ([175ade3](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/175ade318c1cbb66c157bb5b4fc2bfa82a0672b6))
* validate ingress handle arguments once in the ServiceHandle constructor ([#150](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/150)) ([cb965a0](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/cb965a0e8f95b2b06f703d2ed50086b6f36ce4c6))

## [0.4.1](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.4.0...v0.4.1) (2026-10-24)


### Bug Fixes

* pull the Restate image from docker.restate.dev ([#135](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/135)) ([7bfc3f3](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/7bfc3f33ac6752bf8f1c08b3cafb23d054cd9edf))

## [0.4.0](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.3.1...v0.4.0) (2026-10-24)


### Features

* add workflow lookup and a scope-bound client to RestateClient ([#128](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/128)) ([1b79e77](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1b79e77f2eac9ebc33599ff72998b73dacc36f38))
* add optional entry names to state operations ([#130](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/130)) ([6c52b19](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/6c52b19e40a8331cbe89171c15d2386d84c40de2))
* cancel invocations through the admin API ([#127](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/127)) ([9a9ef23](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/9a9ef23e8fe7ac6b14707bbb258430c028e386b3))
* unnamed signals return a handle carrying their index ([#129](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/129)) ([3164af4](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/3164af415936b1ca2dbfd2514a7a0b53870b36f7))


### Bug Fixes

* **generator:** report IRunContext handler parameters as their own error ([#126](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/126)) ([e549b88](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e549b885fddcb60d0befc28175359e1362de1cc6))
* report the invocation id on call futures ([#125](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/125)) ([2cc87c6](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/2cc87c64e9add1a2cfc9df5bac3c111f735000cb))
* validate and record flow-control options in MockContext ([#124](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/124)) ([dd5f400](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/dd5f40083c93753d8d249fa0891e1e1561b0a6fa))

## [0.3.1](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.3.0...v0.3.1) (2026-10-24)


### Bug Fixes

* compare command name, target and key when replaying ([#117](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/117)) ([1e9f5e6](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1e9f5e699fe22b65635bba0c1c41a85db32b52eb))
* honour journaled completion order when combinators replay ([#116](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/116)) ([12c64e9](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/12c64e9dcf001720ef2751cbcb0a10a3d1bfe150))
* pin restate-server 1.8 and derive the harness image from docker-compose.yml ([#118](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/118)) ([a2ff7f2](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/a2ff7f201110c4ca1eaff98fa1221e7f0eb970f5))
* reject scope and limit key below protocol v7 ([#114](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/114)) ([e930c2a](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e930c2a825fa957c1ecaa91c1f941e8b462f15b1))
* report journal mismatch as retryable error 570 ([#115](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/115)) ([1c754df](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/1c754df2f671d4321270c557d5119c3fcdf52370))
* seed durable random from the invocation id on protocol v5 ([#113](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/113)) ([9185888](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/91858889b0e4ce7eda004fe5e054c2e24270562f))
* use the canonical ingress routes and escape path segments in the ingress client ([#112](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/112)) ([d3ef311](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/d3ef311530c951ff7038326ae04d37157fdadff0))

## [0.3.0](https://github.com/BeshoyHindy/restate-sdk-dotnet/compare/v0.2.1...v0.3.0) (2026-09-15)


### Features

* awaitable signals on the handler context ([#97](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/97)) ([a9d0895](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/a9d08955960e12972321ff74c33365b1f83467f5))
* resolve and reject signals through the invocation handle ([#98](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/98)) ([b9ccc0e](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/b9ccc0e4e0e48e8e98d27a3486727e654fc79c89))
* scope and limit key for calls, sends, and the ingress client ([#96](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/96)) ([2ce90b1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/2ce90b1031e6096c1d60f0d7c306523ef7bca309))
* typed ingress exception carrying the Restate error source and code ([#95](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/95)) ([bf2cfe5](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/bf2cfe5a520c5624fd9d68cbae905c78b06c07d9))


### Bug Fixes

* fail with a journal mismatch error instead of hanging on non-deterministic replay ([#93](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/93)) ([20beb57](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/20beb57dc32b062b5d15604f2e8046421c37af24))
* **generator:** recognise interface context types and case-insensitive run handler ([#87](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/87)) ([e8e1e29](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/e8e1e293a9100bfd5b8562db340bd7b412e9376e))
* **generator:** reject context parameters the invoker cannot supply ([#100](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/100)) ([78e5d5b](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/78e5d5b666193b4a89f8a5692bfda6c4852f739e))
* honour requested manifest version when Accept is */* ([#86](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/86)) ([8d130e1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/8d130e187baa107889b6ab13af2ea57ebaf28e20))
* honour RetryPolicy when a Run is re-executed after replay ([#83](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/83)) ([d01e9c1](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/d01e9c14ea2768ed246782da11d1b3df02370895))
* include PathBase in request identity audience ([#85](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/85)) ([3620b18](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/3620b18af0cbc471a1af749e5af051f76da9ad32))
* make lazy durable futures safe to await more than once ([#94](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/94)) ([b448355](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/b448355e711a7b6401f11d61816162310f4a5dbb))
* propose failure for the replayed run when retries are exhausted ([#99](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues/99)) ([00c01cb](https://github.com/BeshoyHindy/restate-sdk-dotnet/commit/00c01cbe1c0aa4b43147bbaa8944a24b2bb82ed7))

## [Unreleased]

## [0.2.1] - 2026-07-12

### Fixed

- `RestateClient.Send` now uses the ingress `/send` endpoint (including delayed sends) instead of
  an unsupported `x-restate-mode` header, validates returned invocation IDs, and supports explicit
  reflection JSON configuration through `RestateClientOptions`.

## [0.2.0] - 2026-07-11

### Added

- Service protocol V7 support, negotiated per request from the `Content-Type`; V5 remains the
  minimum. Unsupported versions are rejected with 415, and the response content-type now echoes
  the negotiated version instead of a hardcoded v6.
- Suspension: invocations blocked on durable results (sleeps, awakeables, calls, promises) emit
  a `SuspensionMessage` and release the connection when the input stream closes, instead of
  holding the HTTP/2 stream open. Restate re-invokes with the longer journal on completion.
- Request identity verification: configure `publickeyv1_...` keys via `WithIdentityKeys(...)`
  (host builder, `RestateOptions`, or the Lambda handler) to require a valid `x-restate-jwt-v1`
  Ed25519 signature on `/invoke` and `/discover`; unsigned or invalid requests get 401.
  Implemented with a vendored, verify-only Ed25519 — no new dependencies, Native AOT-safe.
- Eager state: state known from the invocation start message is journaled with eager-state
  commands instead of lazy server round-trips.
- Discovery manifest v4 negotiation.
- AOT-safe ingress client: `JsonTypeInfo<T>` overloads across `RestateClient` so Native AOT
  applications can call Restate services without reflection.
- `Any` and `AllSettled` combinators on `Context`, with `SettledResult<T>`
  (adopted from a community contribution by @stevefan1999-personal).
- New package `Restate.Sdk.Testing.Containers`: a testcontainers harness
  (`RestateTestHarness`, `RestateBuilder`/`RestateContainer`) for integration-testing services
  against a real Restate server in Docker.
- Observability: a `Restate.Sdk` meter (invocation counter, duration histogram,
  replayed-commands histogram), enriched invocation spans, opt-in per-operation activities via
  `RestateTelemetryOptions` on all hosting paths, and a replay-aware `ctx.Logger`.
- Public API surface tracked with `Microsoft.CodeAnalysis.PublicApiAnalyzers` across all
  shipped packages.

### Fixed

- Journals containing notifications (produced by suspension/resume) now replay correctly: the
  replay boundary counted only commands, and replayed results were read from command payloads
  instead of completion notifications.
- Replayed `ctx.CancelInvocation` entries no longer fail the invocation on resume.
- `Run` closures whose completion was never journaled are re-executed on replay instead of
  waiting forever.
- Awakeable signal indices no longer collide with the protocol's reserved built-in range, so a
  runtime cancellation can no longer resolve a user awakeable.
- Pending durable waits are failed when the connection dies abnormally (server restart,
  malformed frame), so handlers unwind instead of leaking parked invocations.
- `Any`/`AllSettled`/`WaitAll` propagate suspension instead of recording phantom failures, and
  treat canceled futures as failures rather than hanging.
- Cancelled invocation attempts end with a terminal error frame, keeping Lambda responses
  protocol-valid.
- Partial-state invocations no longer return wrong `Get` results after a `Set` on another key.
- The ingress client no longer throws on first use when reflection serialization is active.
- Identity keys are validated eagerly at configuration time, and configuring keys after Lambda
  handler construction now throws instead of being silently ignored.
- NativeAotCounter and NativeAotSaga sample ports no longer collide with Saga and FanOut.

### Changed

- Invocation hot path allocates less: cached loggers and handler display names, no tracing
  setup when no listener is attached, single-pass JWT decoding.
- Dependency floor: Amazon.Lambda.Core 3.1.1, Amazon.Lambda.APIGatewayEvents 3.0.0,
  Google.Protobuf 3.35, Grpc.Tools 2.81; CI runs against restate-server 1.7.

## [0.1.0-alpha.5] - 2026-02-23

### Changed

- `BuildAwakeableId` rewritten with `System.Buffers.Text.Base64Url` — eliminates 3-4 intermediate string allocations per awakeable
- Serialization hot path (`Run`, `SetState`, `Call`) uses `ArrayPool<byte>` rentals via `CopyToPooled` instead of `.ToArray()` — reduces GC pressure for typical 50-500 byte payloads
- Replay journal entries use `RawMessage.DetachPayload()` ownership transfer — eliminates 1 `byte[]` copy per replayed entry
- `CompletionManager` uses `CompletionSlot` discriminated union struct instead of `ConcurrentDictionary<int, object>` — eliminates boxing of `CompletionResult` on early completions
- `ProtocolReader` single-segment fast paths for header parsing and payload copy — avoids `stackalloc` + `ReadOnlySequence.CopyTo` overhead on the common Kestrel path
- `NegotiateVersion` uses explicit version substring checks instead of loop iteration

### Fixed

- NativeAotCounter sample port 9088 → 9086 to match CI integration test expectations
- NativeAotSaga sample port 9089 → 9087 to match CI integration test expectations

## [0.1.0-alpha.4] - 2026-02-23

### Added

- Retry policy support for `ctx.Run()` side effects with configurable exponential backoff (`RetryPolicy`)
- Idempotency key support via `CallOptions` for service-to-service calls
- `CancelInvocation(string invocationId)` API for cancelling running invocations
- Native AOT support: `BuildAot()`, `AddRestateAot()`, `RegistrationEmitter` source generator
- 5 new samples: FanOut, Saga, NativeAotGreeter, NativeAotCounter, NativeAotSaga
- Mock context support for RetryPolicy, CallOptions, and CancelInvocation in `Restate.Sdk.Testing`
- Interface conformance tests for new API surface

### Fixed

- `ProtocolReader` double-complete on dispose — idempotent guard prevents crash (contributed by @stevefan1999-personal)
- `ProtocolWriter` double-complete on dispose — same idempotent guard pattern
- Journal index misalignment after retry exhaustion when handler continues (saga compensation pattern)
- Sample port conflicts — all 9 samples now have unique ports (9080–9089)
- Solution file updated to include all new sample projects

## [0.1.0-alpha.3] - 2026-02-12

### Fixed

- Lambda handler API: use generic `Bind<T>()` instead of `Action<Type>` for type-safe handler registration

## [0.1.0-alpha.2] - 2026-02-11

### Fixed

- NuGet packages missing README on nuget.org — `PackageReadmeFile` condition blocked by MSBuild import order, and `PackagePath` used backslash instead of forward slash

## [0.1.0-alpha.1] - 2026-02-11

### Added

- Core SDK (`Restate.Sdk`) with full context hierarchy: `Context`, `ObjectContext`, `SharedObjectContext`, `WorkflowContext`, `SharedWorkflowContext`
- Context interfaces: `IContext`, `ISharedObjectContext`, `IObjectContext`, `ISharedWorkflowContext`, `IWorkflowContext` for utility methods, type constraints, and documentation
- Service types: `[Service]`, `[VirtualObject]`, `[Workflow]`
- Handler attributes: `[Handler]`, `[SharedHandler]` with handler-level configuration via `HandlerAttributeBase`
- Durable execution primitives: `Run`, `RunAsync`, `Sleep`, `After`
- Service-to-service communication: `Call`, `CallFuture`, `Send` with typed clients
- State management: `Get`, `Set`, `Clear`, `ClearAll`, `StateKeys` via `StateKey<T>`
- Awakeable support: `Awakeable`, `ResolveAwakeable`, `RejectAwakeable`
- Workflow promises: `Promise`, `PeekPromise`, `ResolvePromise`, `RejectPromise`
- Invocation tracking: `Attach`, `GetInvocationOutput`
- Durable future combinators: `IDurableFuture<T>`, `All`, `Race`, `WaitAll`
- Deterministic utilities: `DurableRandom`, `Now()`
- Replay-aware logging: `DurableConsole` with `ReplayAwareInterpolatedStringHandler`
- Ingress client (`RestateClient`) for external service invocation
- Source generator (`Restate.Sdk.Generators`) bundled into Restate.Sdk NuGet package (no separate install needed)
- Source generator diagnostics: RESTATE001-009, including compile-time TimeSpan validation (RESTATE009)
- Source generator hardening: `#pragma warning disable` on generated code, null checks in deserializers
- Testing package (`Restate.Sdk.Testing`) with `MockContext`, `MockObjectContext`, `MockWorkflowContext`, `MockSharedObjectContext`, `MockSharedWorkflowContext`
- Testing features: deterministic `CurrentTime`, `SetupCallFailure()`, `RegisterClient<T>()`, call/send/sleep recording
- AWS Lambda adapter (`Restate.Sdk.Lambda`) with `RestateLambdaHandler`
- ASP.NET Core integration: `AddRestate()` / `MapRestate()` DI extensions
- Quick-start host: `RestateHost.CreateBuilder()`
- Native AOT and trimming compatibility (`IsAotCompatible`, `IsTrimmable`)
- Per-package NuGet descriptions for Testing and Lambda packages
- Pack verification in CI pipeline (validates generator bundling on every PR)
- Version validation in publish workflow (tag must match Directory.Build.props)
- GitHub Release creation on tag push
- Release process guide (RELEASING.md)
- 4 sample applications: Greeter, Counter, TicketReservation, SignupWorkflow
- BenchmarkDotNet microbenchmarks for protocol layer and serialization
- Community files: CONTRIBUTING.md, DECISION_LOG.md, issue templates, CodeQL, Dependabot

### Fixed

- Protocol layer hang caused by incorrect `PipeReader.AdvanceTo(consumed, buffer.End)` — fixed to `AdvanceTo(consumed)`
- `ProposeRunCompletion` encoding: raw bytes instead of nested Value
- `CallCompletion` / `CallInvocationIdCompletion` IDs were swapped (0x800D/0x800E)
- PipeReader cleanup race condition in InvocationHandler (await incoming task before completing reader)

### Removed

- `RunOptions` struct (was empty, never used by the protocol layer)
