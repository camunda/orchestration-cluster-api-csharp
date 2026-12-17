> **This file is no longer updated.** Release notes for later versions are on
> [GitHub Releases](https://github.com/camunda/orchestration-cluster-api-csharp/releases):
> releases no longer commit to the release branch (camunda/sdk-infra#157).

# [11.0.0-alpha.46](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.45...v11.0.0-alpha.46) (2026-12-17)


### Bug Fixes

* **worker:** back off activation exponentially on transient errors ([#733](https://github.com/camunda/orchestration-cluster-api-csharp/issues/733)) ([73381c5](https://github.com/camunda/orchestration-cluster-api-csharp/commit/73381c5e3485cc5f5980b4a165c272e314b1ecf3)), closes [#729](https://github.com/camunda/orchestration-cluster-api-csharp/issues/729)

# [11.0.0-alpha.45](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.44...v11.0.0-alpha.45) (2026-12-16)


### Features

* fail fast on backpressure for initiating calls ([#721](https://github.com/camunda/orchestration-cluster-api-csharp/issues/721)) ([eadf56e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/eadf56e8bf813e4a8cbd17cb3092108752bf5844)), closes [camunda/orchestration-cluster-api-ada#99](https://github.com/camunda/orchestration-cluster-api-ada/issues/99)

# [11.0.0-alpha.44](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.43...v11.0.0-alpha.44) (2026-12-16)


### Bug Fixes

* don't auto-retry createProcessInstance after an unknown outcome ([#718](https://github.com/camunda/orchestration-cluster-api-csharp/issues/718)) ([57ae81a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/57ae81a5290aa9dcd93b5bfd9efff5d000e084ec)), closes [#717](https://github.com/camunda/orchestration-cluster-api-csharp/issues/717)

# [11.0.0-alpha.43](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.42...v11.0.0-alpha.43) (2026-12-14)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([51921be](https://github.com/camunda/orchestration-cluster-api-csharp/commit/51921beb910319bd8c8048d095f60dbe14ab9b67))

# [11.0.0-alpha.42](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.41...v11.0.0-alpha.42) (2026-12-14)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([53096b2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/53096b26e3482833b5205c9da04af52cf9bf8ba2))

# [11.0.0-alpha.41](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.40...v11.0.0-alpha.41) (2026-12-14)


### Bug Fixes

* deserialize every discriminator value mapped to a shared schema ([#692](https://github.com/camunda/orchestration-cluster-api-csharp/issues/692)) ([a85946f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a85946fcb2b6c14449ba8be85c7ef0075b79a505))

# [11.0.0-alpha.40](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.39...v11.0.0-alpha.40) (2026-12-14)


### Features

* regenerate from spec main and refresh public API baseline ([#687](https://github.com/camunda/orchestration-cluster-api-csharp/issues/687)) ([c819def](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c819deff3d0e5de3853f53a626d9fc78d945aaa4))

# [11.0.0-alpha.39](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.38...v11.0.0-alpha.39) (2026-12-09)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([cc39981](https://github.com/camunda/orchestration-cluster-api-csharp/commit/cc399817a50f8161123ed90db1d6902f90b40d99))

# [11.0.0-alpha.38](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.37...v11.0.0-alpha.38) (2026-12-09)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([71fc636](https://github.com/camunda/orchestration-cluster-api-csharp/commit/71fc63668f9ff47c3f74c5638168934b5dcff380))

# [11.0.0-alpha.37](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.36...v11.0.0-alpha.37) (2026-12-08)


### Features

* add example coverage for searchCases ([#659](https://github.com/camunda/orchestration-cluster-api-csharp/issues/659)) ([ad9d5a1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ad9d5a1c8246306ae5ef052725078bc59edbe884))

# [11.0.0-alpha.36](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.35...v11.0.0-alpha.36) (2026-12-08)


### Features

* settle and handler contract machines, kernel-routed worker settle ([#653](https://github.com/camunda/orchestration-cluster-api-csharp/issues/653)) ([d20755d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d20755ddd38f12a72f93badda2d5425b32eaec8e)), closes [#652](https://github.com/camunda/orchestration-cluster-api-csharp/issues/652) [#652](https://github.com/camunda/orchestration-cluster-api-csharp/issues/652)

# [11.0.0-alpha.35](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.34...v11.0.0-alpha.35) (2026-12-08)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([913ab9e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/913ab9e0c8237df981c726a17ffcdda7d51a6260))

# [11.0.0-alpha.34](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.33...v11.0.0-alpha.34) (2026-12-07)


### Bug Fixes

* **gen:** map typed allOf ref to composite filter property to its ref ([#647](https://github.com/camunda/orchestration-cluster-api-csharp/issues/647)) ([5c2dcd3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5c2dcd35deb7fa68d85f7cab130d304f6b601c7c)), closes [#644](https://github.com/camunda/orchestration-cluster-api-csharp/issues/644)

# [11.0.0-alpha.33](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.32...v11.0.0-alpha.33) (2026-12-07)


### Bug Fixes

* send no body when a schemaless optional body is omitted ([#646](https://github.com/camunda/orchestration-cluster-api-csharp/issues/646)) ([ddc58d4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ddc58d40dad380794ad946db6eb79dd703e41041)), closes [#643](https://github.com/camunda/orchestration-cluster-api-csharp/issues/643)


### Features

* regenerate from spec main and refresh public API baseline ([#648](https://github.com/camunda/orchestration-cluster-api-csharp/issues/648)) ([44afed2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/44afed2343acd4cb1c490bcabd2c50ffe0a40943)), closes [#645](https://github.com/camunda/orchestration-cluster-api-csharp/issues/645)

# [11.0.0-alpha.32](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.31...v11.0.0-alpha.32) (2026-12-07)


### Bug Fixes

* forward every spec field from job worker fail/error surfaces ([#642](https://github.com/camunda/orchestration-cluster-api-csharp/issues/642)) ([e599c3f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e599c3f6068ab13bc27d137fcec8a5a33b9d367f)), closes [#641](https://github.com/camunda/orchestration-cluster-api-csharp/issues/641) [#641](https://github.com/camunda/orchestration-cluster-api-csharp/issues/641)

# [11.0.0-alpha.31](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.30...v11.0.0-alpha.31) (2026-12-07)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([079043c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/079043c4f4c2477551fc6a2a9d45e854d462bd92))


### Features

* add static bearer token auth strategy (BEARER) ([#633](https://github.com/camunda/orchestration-cluster-api-csharp/issues/633)) ([0bf0705](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0bf070537bc9c6465231c8a387991edada8e3e87)), closes [#632](https://github.com/camunda/orchestration-cluster-api-csharp/issues/632)
* document post-quantum TLS and guard against TLS pinning ([#631](https://github.com/camunda/orchestration-cluster-api-csharp/issues/631)) ([5da0d59](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5da0d593085724e9dd88c2fccb3bad23babdfab2)), closes [#630](https://github.com/camunda/orchestration-cluster-api-csharp/issues/630)
* TLS hardening with opt-in revocation and weak-key warnings ([#637](https://github.com/camunda/orchestration-cluster-api-csharp/issues/637)) ([868ed6d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/868ed6dac7111a7a20cd1636f124e02c392a4802)), closes [#636](https://github.com/camunda/orchestration-cluster-api-csharp/issues/636)

# [11.0.0-alpha.30](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.29...v11.0.0-alpha.30) (2026-12-02)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([210f74e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/210f74e9023a7901e53da305b1d4073ae1cbb888))

# [11.0.0-alpha.29](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.28...v11.0.0-alpha.29) (2026-12-01)


### Bug Fixes

* **worker:** keep activation limit useful under routine C8 backpressure ([#614](https://github.com/camunda/orchestration-cluster-api-csharp/issues/614)) ([087cd02](https://github.com/camunda/orchestration-cluster-api-csharp/commit/087cd02a85e3900bc63c515814ad68e5506084b2)), closes [#613](https://github.com/camunda/orchestration-cluster-api-csharp/issues/613)

# [11.0.0-alpha.28](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.27...v11.0.0-alpha.28) (2026-12-01)


### Bug Fixes

* bound unfenced retries at send time and key job-command attribution by client ([#591](https://github.com/camunda/orchestration-cluster-api-csharp/issues/591)) ([4742a3d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4742a3d4bbb048ea44b9aa49215fe6553646a712))
* **gen:** regenerate artifacts [skip ci] ([206e0f7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/206e0f784b6cf0e8aea5377d72a0b721b432b55f))

# [11.0.0-alpha.27](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.26...v11.0.0-alpha.27) (2026-12-01)


### Bug Fixes

* defer local lease ordering to the server on cross-client timeout changes ([#612](https://github.com/camunda/orchestration-cluster-api-csharp/issues/612)) ([7461037](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7461037254e5a7dfdaef39195c9dc4459608ede0)), closes [#611](https://github.com/camunda/orchestration-cluster-api-csharp/issues/611) [#611](https://github.com/camunda/orchestration-cluster-api-csharp/issues/611) [#611](https://github.com/camunda/orchestration-cluster-api-csharp/issues/611)

# [11.0.0-alpha.26](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.25...v11.0.0-alpha.26) (2026-12-01)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([888bfe4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/888bfe48aa16c1076b96b272c43cc97002e1e101))
* order job leases by epoch and freeze deadline after settlement ([#610](https://github.com/camunda/orchestration-cluster-api-csharp/issues/610)) ([45094f8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/45094f86c0679944738004ce4639c7c2699a3f29)), closes [#609](https://github.com/camunda/orchestration-cluster-api-csharp/issues/609) [#609](https://github.com/camunda/orchestration-cluster-api-csharp/issues/609) [#609](https://github.com/camunda/orchestration-cluster-api-csharp/issues/609) [#609](https://github.com/camunda/orchestration-cluster-api-csharp/issues/609)

# [11.0.0-alpha.25](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.24...v11.0.0-alpha.25) (2026-12-01)


### Bug Fixes

* refuse stale job settlement after lease expiry or supersession ([#607](https://github.com/camunda/orchestration-cluster-api-csharp/issues/607)) ([72c6c12](https://github.com/camunda/orchestration-cluster-api-csharp/commit/72c6c12cb6f47d50a14fa46de2a61703463597ad)), closes [#606](https://github.com/camunda/orchestration-cluster-api-csharp/issues/606)

# [11.0.0-alpha.24](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.23...v11.0.0-alpha.24) (2026-12-01)


### Features

* run retry, backpressure and job worker through the contract kernel ([#603](https://github.com/camunda/orchestration-cluster-api-csharp/issues/603)) ([6d589d5](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6d589d58f82da6a8ff2fb70398f08eefe8b1e515)), closes [#595](https://github.com/camunda/orchestration-cluster-api-csharp/issues/595)

# [11.0.0-alpha.23](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.22...v11.0.0-alpha.23) (2026-12-01)


### Bug Fixes

* run a client given TimeProvider.System on the non-decreasing live clock ([#605](https://github.com/camunda/orchestration-cluster-api-csharp/issues/605)) ([a4d7fa2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a4d7fa27b9d03f3aed80694a58c9dd56142b34c5))

# [11.0.0-alpha.22](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.21...v11.0.0-alpha.22) (2026-11-30)


### Features

* add example coverage for getVariableHistoryItem ([#594](https://github.com/camunda/orchestration-cluster-api-csharp/issues/594)) ([82c08b1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/82c08b12b06be30d9b395357215112917fed2cb4))

# [11.0.0-alpha.21](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.20...v11.0.0-alpha.21) (2026-11-30)


### Bug Fixes

* **worker:** skip automatic complete when handler sent a terminal command ([#590](https://github.com/camunda/orchestration-cluster-api-csharp/issues/590)) ([938e5b2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/938e5b2e58fc71894014c3b8ba87b1596f2d89c2)), closes [#586](https://github.com/camunda/orchestration-cluster-api-csharp/issues/586)

# [11.0.0-alpha.20](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.19...v11.0.0-alpha.20) (2026-11-29)


### Features

* fence job-command retries with lease tokens and add unfenced switch ([#585](https://github.com/camunda/orchestration-cluster-api-csharp/issues/585)) ([8197191](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8197191c812f229c899eb754ef202602010fab61)), closes [#584](https://github.com/camunda/orchestration-cluster-api-csharp/issues/584) [#584](https://github.com/camunda/orchestration-cluster-api-csharp/issues/584)

# [11.0.0-alpha.19](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.18...v11.0.0-alpha.19) (2026-11-28)


### Bug Fixes

* retry job commands only when not applied (429/503) ([#580](https://github.com/camunda/orchestration-cluster-api-csharp/issues/580)) ([9160297](https://github.com/camunda/orchestration-cluster-api-csharp/commit/91602974639cd13b355bdf2b189adb1a262fc28c)), closes [#579](https://github.com/camunda/orchestration-cluster-api-csharp/issues/579) [#579](https://github.com/camunda/orchestration-cluster-api-csharp/issues/579)

# [11.0.0-alpha.18](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.17...v11.0.0-alpha.18) (2026-11-25)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([7879d9a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7879d9a967d825ce91f716d71ca780fc5c82104b))
* reject unknown enum values instead of reading them as the first member ([#575](https://github.com/camunda/orchestration-cluster-api-csharp/issues/575)) ([7ee65c9](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7ee65c902803edbb442d58837d0b57dd135adb3a))

# [11.0.0-alpha.17](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.16...v11.0.0-alpha.17) (2026-11-25)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([255bcc3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/255bcc34a6edeb8fa51504cdb3885f2bfda421e4))


### Features

* add example coverage for createProbe, activateProbes, answerProbe ([#574](https://github.com/camunda/orchestration-cluster-api-csharp/issues/574)) ([0d57d1b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0d57d1b5846d1616fcf9c3bfda08411b12ba382e))

# [11.0.0-alpha.16](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.15...v11.0.0-alpha.16) (2026-11-24)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([8c0bdda](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8c0bdda5eb9a818e0cbe74146193456c8c11fb29))


### Features

* add example coverage for searchVariableHistory ([#572](https://github.com/camunda/orchestration-cluster-api-csharp/issues/572)) ([a4b212f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a4b212fa48649989f9e22d98defc091c1eb626b4))

# [11.0.0-alpha.15](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.14...v11.0.0-alpha.15) (2026-11-21)


### Features

* **gen:** use bundler 2.5 default-tenant metadata ([#567](https://github.com/camunda/orchestration-cluster-api-csharp/issues/567)) ([c09d6ba](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c09d6ba203be16dbd02a68070060b2d3e2ebf842)), closes [#566](https://github.com/camunda/orchestration-cluster-api-csharp/issues/566)

# [11.0.0-alpha.14](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.13...v11.0.0-alpha.14) (2026-11-21)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([37ff67f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/37ff67fd37af870eb56529cdf1de81471ec18912))
* inject default tenant when any body variant has an optional tenantId ([#565](https://github.com/camunda/orchestration-cluster-api-csharp/issues/565)) ([baa59b1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/baa59b196a5f227c9dd2c1ebf1139ff2be669ed2)), closes [#564](https://github.com/camunda/orchestration-cluster-api-csharp/issues/564)

# [11.0.0-alpha.13](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.12...v11.0.0-alpha.13) (2026-11-20)


### Bug Fixes

* reuse one token http client per auth handler ([#526](https://github.com/camunda/orchestration-cluster-api-csharp/issues/526)) ([b416c18](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b416c18354840be34fe43099349a5938a20fb16a)), closes [#521](https://github.com/camunda/orchestration-cluster-api-csharp/issues/521) [#521](https://github.com/camunda/orchestration-cluster-api-csharp/issues/521)

# [11.0.0-alpha.12](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.11...v11.0.0-alpha.12) (2026-11-19)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([1c91319](https://github.com/camunda/orchestration-cluster-api-csharp/commit/1c91319e7898d347e4495482e6932333664500e7))

# [11.0.0-alpha.11](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.10...v11.0.0-alpha.11) (2026-11-19)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([9f8241e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9f8241e6ad49d56d780ab5ba2ac33569bb4e68cb))


### Features

* send attributable user-agent on rest and oauth requests ([#556](https://github.com/camunda/orchestration-cluster-api-csharp/issues/556)) ([b66a07d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b66a07d0adadc2d4aea4c987d05f5589e42317a8)), closes [#555](https://github.com/camunda/orchestration-cluster-api-csharp/issues/555)

# [11.0.0-alpha.11](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.10...v11.0.0-alpha.11) (2026-11-18)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([9f8241e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9f8241e6ad49d56d780ab5ba2ac33569bb4e68cb))

# [11.0.0-alpha.10](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.9...v11.0.0-alpha.10) (2026-11-14)


### Bug Fixes

* **gen:** pin generated enum member values with an append-only ledger ([6bd5c8e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6bd5c8e939dc0c472b72ead7046b5b14790b38f0)), closes [#535](https://github.com/camunda/orchestration-cluster-api-csharp/issues/535)

# [11.0.0-alpha.9](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.8...v11.0.0-alpha.9) (2026-11-12)


### Features

* support clearing x-clearable date-time properties ([#509](https://github.com/camunda/orchestration-cluster-api-csharp/issues/509)) ([f7b7f1a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f7b7f1ac1649a5654ab1a4c380c94e5f14176dba)), closes [camunda/camunda#68710](https://github.com/camunda/camunda/issues/68710) [camunda/camunda#68710](https://github.com/camunda/camunda/issues/68710) [camunda/camunda#66422](https://github.com/camunda/camunda/issues/66422) [#66678](https://github.com/camunda/orchestration-cluster-api-csharp/issues/66678) [#67591](https://github.com/camunda/orchestration-cluster-api-csharp/issues/67591)

# [11.0.0-alpha.8](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.7...v11.0.0-alpha.8) (2026-11-11)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([30701a8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/30701a8d76ee352a67f7319cc4fc650447d084b4))
* pass the Vault JWT secrets to sdk-slack-community-notify ( [#498](https://github.com/camunda/orchestration-cluster-api-csharp/issues/498) ) ([32a9d34](https://github.com/camunda/orchestration-cluster-api-csharp/commit/32a9d348c541de0f1a6606d2f6a467c243ea2e62))

# [11.0.0-alpha.7](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.6...v11.0.0-alpha.7) (2026-11-04)


### Features

* support lookupUserTask and typed expression tenantId ([#493](https://github.com/camunda/orchestration-cluster-api-csharp/issues/493)) ([605e8ef](https://github.com/camunda/orchestration-cluster-api-csharp/commit/605e8ef7a36c6abe2ebfcc05850c795afe923753)), closes [camunda/camunda#67949](https://github.com/camunda/camunda/issues/67949)

# [11.0.0-alpha.6](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.5...v11.0.0-alpha.6) (2026-10-28)


### Bug Fixes

* refresh public API baseline for upstream spec drift ([#483](https://github.com/camunda/orchestration-cluster-api-csharp/issues/483)) ([fdac496](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fdac49672736f8fc6bb03b5342cc43212a80e4ae))

# [11.0.0-alpha.5](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.4...v11.0.0-alpha.5) (2026-10-28)


### Bug Fixes

* retry HttpSdkException 429/503/500 and feed adaptive backpressure ([#480](https://github.com/camunda/orchestration-cluster-api-csharp/issues/480)) ([22fb5a3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/22fb5a3447415bf89b5fb0a414a1a658d58f315c)), closes [#479](https://github.com/camunda/orchestration-cluster-api-csharp/issues/479) [#479](https://github.com/camunda/orchestration-cluster-api-csharp/issues/479) [#479](https://github.com/camunda/orchestration-cluster-api-csharp/issues/479)

# [11.0.0-alpha.4](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.3...v11.0.0-alpha.4) (2026-10-25)


### Bug Fixes

* align optional request bodies with JS SDK and add addClock example ([#472](https://github.com/camunda/orchestration-cluster-api-csharp/issues/472)) ([8d872f7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8d872f7748152cb07be0fd1c48b5d2c0c27b9e13)), closes [#123](https://github.com/camunda/orchestration-cluster-api-csharp/issues/123) [#469](https://github.com/camunda/orchestration-cluster-api-csharp/issues/469)
* resolve cluster-admin operations against the bare root server ([#471](https://github.com/camunda/orchestration-cluster-api-csharp/issues/471)) ([43cf56b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/43cf56b2a3d872930546b43ce73082e7e293378b)), closes [#470](https://github.com/camunda/orchestration-cluster-api-csharp/issues/470) [#470](https://github.com/camunda/orchestration-cluster-api-csharp/issues/470)


### Features

* add example coverage for addClock ([#468](https://github.com/camunda/orchestration-cluster-api-csharp/issues/468)) ([677cec9](https://github.com/camunda/orchestration-cluster-api-csharp/commit/677cec9f3af67d592f33995cd3c93526579a54b2))

# [11.0.0-alpha.3](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.2...v11.0.0-alpha.3) (2026-10-20)


### Features

* add example coverage for getClock ([#466](https://github.com/camunda/orchestration-cluster-api-csharp/issues/466)) ([74d6956](https://github.com/camunda/orchestration-cluster-api-csharp/commit/74d6956990df10690be26f9394d66068ed89a226))

# [11.0.0-alpha.2](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v11.0.0-alpha.1...v11.0.0-alpha.2) (2026-10-18)


### Bug Fixes

* **gen:** regenerate for nullable legacy result fields and batch filter docs ([#464](https://github.com/camunda/orchestration-cluster-api-csharp/issues/464)) ([f9ab432](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f9ab4323a0c9861a23d05b0350611df15d487755))

# [11.0.0-alpha.1](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0...v11.0.0-alpha.1) (2026-10-14)


### Features

* begin SDK 11 development for Camunda server 8.11 ([#460](https://github.com/camunda/orchestration-cluster-api-csharp/issues/460)) ([bdcdf42](https://github.com/camunda/orchestration-cluster-api-csharp/commit/bdcdf42eacbb823fc5b0b3b8273c2acda7b01f9c))


### BREAKING CHANGES

* SDK major version bumped from 10 to 11

* docs: pin the spec in the stable release commit

The first release on a new stable line runs the full generation
pipeline, so the SPEC_REF defaults on that branch must already point at
the new server branch, or the package is generated from the previous
server's spec.

* chore: keep the stable branch from releasing before the spec is pinned

Address review on the runbook. Every push to stable/** starts
release.yml, whose generate job commits any drift as fix(gen), a
release-worthy commit. Creating the branch at the cut point could
therefore try to release from the previous server's spec before the
pin landed, racing the main bump.

The branch is now created with the spec pin as its first commit,
marked to skip CI, so the first release run is the deliberate release
commit, against the pinned spec.

# [10.0.0-alpha.31](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.30...v10.0.0-alpha.31) (2026-10-08)


### Features

* draw runtime jitter from an injected, seedable IRandomSource ([#455](https://github.com/camunda/orchestration-cluster-api-csharp/issues/455)) ([6a22f88](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6a22f88e9f5a301b60fd00e208801984130ea8e5)), closes [camunda/sdk-infra#50](https://github.com/camunda/sdk-infra/issues/50) [#pragma](https://github.com/camunda/orchestration-cluster-api-csharp/issues/pragma)

# [10.0.0-alpha.30](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.29...v10.0.0-alpha.30) (2026-09-30)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([d199286](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d19928610241d7d2299ec2e4793c06197617b947))


### Features

* opt out of automatic /v2 suffix via CAMUNDA_REST_ADDRESS_EXACT ([#451](https://github.com/camunda/orchestration-cluster-api-csharp/issues/451)) ([367616a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/367616adbfb96c4ed046b03c09e8ab6b92647221)), closes [#430](https://github.com/camunda/orchestration-cluster-api-csharp/issues/430) [#122](https://github.com/camunda/orchestration-cluster-api-csharp/issues/122) [#122](https://github.com/camunda/orchestration-cluster-api-csharp/issues/122)

# [10.0.0-alpha.29](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.28...v10.0.0-alpha.29) (2026-09-27)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([1956934](https://github.com/camunda/orchestration-cluster-api-csharp/commit/195693499002a4cc9cff9c625c97bf7bad5e3d1e))

# [10.0.0-alpha.28](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.27...v10.0.0-alpha.28) (2026-09-24)


### Features

* honor job leases across worker complete, fail, and throw-error ([#447](https://github.com/camunda/orchestration-cluster-api-csharp/issues/447)) ([a0cfa92](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a0cfa92962f0b13b5e1187daa6dd7f476e306792)), closes [camunda/camunda#62777](https://github.com/camunda/camunda/issues/62777) [#437](https://github.com/camunda/orchestration-cluster-api-csharp/issues/437)

# [10.0.0-alpha.27](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.26...v10.0.0-alpha.27) (2026-09-23)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([fc8e59e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fc8e59e085f839bbb820d5376e4cb0af989efb31))


### Features

* add example coverage for getClusterUpgradeStatus ([#444](https://github.com/camunda/orchestration-cluster-api-csharp/issues/444)) ([e6d9e41](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e6d9e415af8133597a423b59e762b519cf4d7bbe))

# [10.0.0-alpha.26](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.25...v10.0.0-alpha.26) (2026-09-15)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([b9f67f1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b9f67f11f8f3878321463544e5512b1b663be0f2))

# [10.0.0-alpha.25](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.24...v10.0.0-alpha.25) (2026-09-14)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([c649e38](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c649e381736ad6a5ffb8ce6bdbf4c5d29d686adb))

# [10.0.0-alpha.24](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.23...v10.0.0-alpha.24) (2026-09-11)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([393b5f8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/393b5f83f0d5d0e82baead819a60585a9e738e13))
* serialize query and path params with invariant ISO 8601 format ([#434](https://github.com/camunda/orchestration-cluster-api-csharp/issues/434)) ([f66e30e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f66e30ef4a8407d7f5997d55bbf5d10eb9d66b29)), closes [#433](https://github.com/camunda/orchestration-cluster-api-csharp/issues/433)

# [10.0.0-alpha.23](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.22...v10.0.0-alpha.23) (2026-09-07)


### Bug Fixes

* **release:** retry semantic-release in place on push-race failure ([#423](https://github.com/camunda/orchestration-cluster-api-csharp/issues/423)) ([7c08366](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7c08366bc1c35c4d3f147fd136335e8e4f85581e))

# [10.0.0-alpha.22](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.21...v10.0.0-alpha.22) (2026-09-04)


### Bug Fixes

* **test:** stop EngineTimeProviderTests timer-cancellation test racing a fixed 150ms window ([#424](https://github.com/camunda/orchestration-cluster-api-csharp/issues/424)) ([173f019](https://github.com/camunda/orchestration-cluster-api-csharp/commit/173f019048f291aa606ae00f1d58c8f9b1138fd0))

# [10.0.0-alpha.21](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.20...v10.0.0-alpha.21) (2026-09-04)


### Bug Fixes

* **gen:** regenerate artifacts [skip ci] ([2074522](https://github.com/camunda/orchestration-cluster-api-csharp/commit/20745220133c974668d76b66bae78a92011dd026))

# [10.0.0-alpha.20](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.19...v10.0.0-alpha.20) (2026-08-28)


### Features

* bind SDK cadence to the engine clock with EngineTimeProvider ([#419](https://github.com/camunda/orchestration-cluster-api-csharp/issues/419)) ([7ab335d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7ab335d419918bdb59d086611fc60369672a4bad)), closes [#402](https://github.com/camunda/orchestration-cluster-api-csharp/issues/402) [#450](https://github.com/camunda/orchestration-cluster-api-csharp/issues/450) [#450](https://github.com/camunda/orchestration-cluster-api-csharp/issues/450) [#412](https://github.com/camunda/orchestration-cluster-api-csharp/issues/412) [#450](https://github.com/camunda/orchestration-cluster-api-csharp/issues/450)

# [10.0.0-alpha.19](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.18...v10.0.0-alpha.19) (2026-08-26)


### Features

* resolve SDK runtime cadence and handler-facing time through an injected TimeProvider ([#412](https://github.com/camunda/orchestration-cluster-api-csharp/issues/412)) ([3406d54](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3406d54ed8410f9eec3cdb8619b8c2ca1ad4a8a4)), closes [camunda/orchestration-cluster-api-js#450](https://github.com/camunda/orchestration-cluster-api-js/issues/450) [camunda/orchestration-cluster-api-csharp#402](https://github.com/camunda/orchestration-cluster-api-csharp/issues/402) [#pragma](https://github.com/camunda/orchestration-cluster-api-csharp/issues/pragma) [hi#water](https://github.com/hi/issues/water) [hi#water](https://github.com/hi/issues/water) [camunda/sdk-infra#50](https://github.com/camunda/sdk-infra/issues/50) [#450](https://github.com/camunda/orchestration-cluster-api-csharp/issues/450)

# [10.0.0-alpha.18](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.17...v10.0.0-alpha.18) (2026-08-24)


### Bug Fixes

* regenerate SDK for agent-instance spec drift breaking main ([#409](https://github.com/camunda/orchestration-cluster-api-csharp/issues/409)) ([4daa4c1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4daa4c14c16e7fca52da5628d1b67996bca64981))


### Features

* add example coverage for getClusterExportingStatus, pauseClusterExporting, resumeClusterExporting, takeHistoryBackupAsClusterAdmin, listHistoryBackupsAsClusterAdmin, getHistoryBackupAsClusterAdmin, deleteHistoryBackupAsClusterAdmin ([#400](https://github.com/camunda/orchestration-cluster-api-csharp/issues/400)) ([c2c4e3e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c2c4e3eada7fa53d647d5c6ddecf2fd72cf73987))
* add example coverage for takeRuntimeBackupAsClusterAdmin, listRuntimeBackupsAsClusterAdmin, getRuntimeBackupStateAsClusterAdmin, deleteRuntimeBackupStateAsClusterAdmin, syncRuntimeBackupStateAsClusterAdmin, getRuntimeBackupAsClusterAdmin, deleteRuntimeBackupAsClusterAdmin ([#404](https://github.com/camunda/orchestration-cluster-api-csharp/issues/404)) ([3f0996b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3f0996b937599dfed5118c2e03442a8f43a0f9dd)), closes [#403](https://github.com/camunda/orchestration-cluster-api-csharp/issues/403)
* add example coverage for triggerClusterRebalance, getClusterRebalance, cancelClusterRebalance ([#406](https://github.com/camunda/orchestration-cluster-api-csharp/issues/406)) ([a10eb28](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a10eb28a844a208fb5eb5ac340727cce7df2b9be)), closes [#405](https://github.com/camunda/orchestration-cluster-api-csharp/issues/405)

# [10.0.0-alpha.17](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.16...v10.0.0-alpha.17) (2026-08-19)


### Features

* **gen:** surface referencedSecrets on expression evaluation results ([#398](https://github.com/camunda/orchestration-cluster-api-csharp/issues/398)) ([3a8c427](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3a8c42727a5c7f95a0d8bba09449ac4e488f5f00))

# [10.0.0-alpha.16](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.15...v10.0.0-alpha.16) (2026-08-18)


### Bug Fixes

* **gen:** regenerate artifacts ([e1b0f5e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e1b0f5e45e8bd2f3c2405036a0a12ad2a1f8816e))


### Features

* add example coverage for restoreAsClusterAdmin, getClusterTopology ([#395](https://github.com/camunda/orchestration-cluster-api-csharp/issues/395)) ([48045db](https://github.com/camunda/orchestration-cluster-api-csharp/commit/48045db11d8f7484009d1a1825bc330d6ed77404))

# [10.0.0-alpha.15](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.14...v10.0.0-alpha.15) (2026-08-14)


### Bug Fixes

* **examples:** group plannedChanges by physical tenant and cover new operations ([#392](https://github.com/camunda/orchestration-cluster-api-csharp/issues/392)) ([deda1ad](https://github.com/camunda/orchestration-cluster-api-csharp/commit/deda1ad353b2df0a46cc83e2f17718efab20450e))

# [10.0.0-alpha.14](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.13...v10.0.0-alpha.14) (2026-08-12)


### Bug Fixes

* **gen:** regenerate artifacts ([3f64c74](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3f64c74d772ce84709aa7557459e863524eab2fd))


### Features

* add example coverage for getAgentDefinition, searchAgentDefinitions ([#389](https://github.com/camunda/orchestration-cluster-api-csharp/issues/389)) ([d653b61](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d653b61c94ba7a32efc20447a515012a8dc039b0))

# [10.0.0-alpha.13](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.12...v10.0.0-alpha.13) (2026-08-10)


### Bug Fixes

* **gen:** regenerate artifacts ([b60ec93](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b60ec93948d1440769638175aa95cd503b6bf9df))


### Features

* add example coverage for searchOwnAuthorizations ([#382](https://github.com/camunda/orchestration-cluster-api-csharp/issues/382)) ([9df2888](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9df2888fcda48fc79704d751a8db07b83617aa7d))

# [10.0.0-alpha.12](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.11...v10.0.0-alpha.12) (2026-08-05)


### Bug Fixes

* **config:** fold only array-shaped IConfiguration sections ([#379](https://github.com/camunda/orchestration-cluster-api-csharp/issues/379)) ([5d75944](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5d75944ac2f52990e54d999be378b7eb3d3424e1)), closes [#377](https://github.com/camunda/orchestration-cluster-api-csharp/issues/377) [#378](https://github.com/camunda/orchestration-cluster-api-csharp/issues/378)

# [10.0.0-alpha.11](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.10...v10.0.0-alpha.11) (2026-08-05)


### Bug Fixes

* **gen:** regenerate artifacts ([d3596f7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d3596f7a02966ff7889d0c59955c02b261ebf3ae))


### Features

* **worker:** support TenantFilter and CAMUNDA_TENANT_IDS in job workers ([#377](https://github.com/camunda/orchestration-cluster-api-csharp/issues/377)) ([47e354e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/47e354e7943a4afcd69000314d0a031a5d91d14c)), closes [#376](https://github.com/camunda/orchestration-cluster-api-csharp/issues/376) [#122](https://github.com/camunda/orchestration-cluster-api-csharp/issues/122)

# [10.0.0-alpha.10](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.9...v10.0.0-alpha.10) (2026-08-05)


### Bug Fixes

* **gen:** regenerate artifacts ([0e956cb](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0e956cb7a6304a73376fc8ad726e13b55d170bdb))

# [10.0.0-alpha.9](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.8...v10.0.0-alpha.9) (2026-08-03)


### Bug Fixes

* **ci:** tell the agent which commands actually gate its work ([#372](https://github.com/camunda/orchestration-cluster-api-csharp/issues/372)) ([5f4d516](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5f4d516cbdfe0a079a64fd8c823a5a037f35fa37))

# [10.0.0-alpha.8](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.7...v10.0.0-alpha.8) (2026-08-03)


### Bug Fixes

* **ci:** put the branch in the prompt and catch untracked leftovers ([#371](https://github.com/camunda/orchestration-cluster-api-csharp/issues/371)) ([1b2d21f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/1b2d21fd3976991c9e00bb6a5d0219c29cca40d7))

# [10.0.0-alpha.7](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.6...v10.0.0-alpha.7) (2026-08-03)


### Bug Fixes

* **gen:** regenerate artifacts ([7884093](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7884093db5b404f1eb87bec4b6be2d097fd13a23))


### Features

* add example coverage for getExportingStatus ([#370](https://github.com/camunda/orchestration-cluster-api-csharp/issues/370)) ([cfd507e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/cfd507e2286be8490cfdafa57c92391c2a43c094))

# [10.0.0-alpha.6](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.5...v10.0.0-alpha.6) (2026-07-31)


### Bug Fixes

* **gen:** regenerate artifacts ([09edf9b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/09edf9be2ea61bf4d6e650ce3ff6e3e0240e3b19))


### Features

* add example coverage for getClusterStatus, getRestoreStatus ([#366](https://github.com/camunda/orchestration-cluster-api-csharp/issues/366)) ([6932b89](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6932b894f8c36f1ebf177bbdd533d53a84e25c3b))

# [10.0.0-alpha.5](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.4...v10.0.0-alpha.5) (2026-07-29)


### Bug Fixes

* **examples:** pass Mode enum to ChangeClusterModeAsync ([8dc5bc4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8dc5bc463d551e4ef8c6ac2f3f9b4d07dbb2cd67))
* **gen:** regenerate artifacts ([bf4d28a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/bf4d28a75482e95ee216a54cd6ca1071eb93168e))


### Features

* add example coverage for listSecrets ([9635b87](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9635b878d16aca315a014e0153ebd2620b0a38fd))

# [10.0.0-alpha.4](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.3...v10.0.0-alpha.4) (2026-07-08)


### chore

* **gen:** signal breaking API surface changes from spec refresh ([781e7b8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/781e7b830adb442e5ae1366fac0b417d6d76dff9))


### BREAKING CHANGES

* **gen:** Iteration renamed to LoopIteration (struct IterationId removed,
LoopIterationId added; JSON wire field 'iteration' -> 'loopIteration').
JobStateEnum adds TIMEOUTUPDATED (=8, wire 'TIMEOUT_UPDATED'). ActivatedJobResult
adds new properties.

# [10.0.0-alpha.3](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.2...v10.0.0-alpha.3) (2026-07-01)


### Features

* add example coverage for getProcessInstanceWaitStateStatistics ([5bf77d3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5bf77d321080fe260ce2d43a0e330bd322cfbb68)), closes [#291](https://github.com/camunda/orchestration-cluster-api-csharp/issues/291)

# [10.0.0-alpha.2](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.1...v10.0.0-alpha.2) (2026-06-29)


### Bug Fixes

* **gen:** regenerate artifacts ([28fb16b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/28fb16b6ed3d59c1979ead8b3efe0b081adfb02d))


### Features

* add updateJobsBatchOperation endpoint ([c52fcec](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c52fcecc63fda6cd1d41e798b62865dada0c71a9))
* add updateJobsBatchOperation endpoint and example coverage ([9abc999](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9abc999baadad9e93b093c2427797fb2ff517076))

# [10.0.0-alpha.1](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v10.0.0-alpha.0...v10.0.0-alpha.1) (2026-06-25)


### Bug Fixes

* **gen:** enforce oneOf semantics in advanced-filter converters ([b6eb9bf](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b6eb9bfe99726e0efaa41203efad2dbee8bb9088))
* **gen:** surface the exact-match branch of advanced-filter oneOf properties ([aee2094](https://github.com/camunda/orchestration-cluster-api-csharp/commit/aee20947e7dcee74332b862a8bdb7846b17d78a2)), closes [#267](https://github.com/camunda/orchestration-cluster-api-csharp/issues/267)

# [9.0.0-alpha.26](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.25...v9.0.0-alpha.26) (2026-06-25)


* feat!: advance main to the 10.x alpha line (Camunda 8.10) ([e607354](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e607354db96b63e1b59208a7a279a8c682a6a561))


### BREAKING CHANGES

* main now publishes the 10.x alpha line targeting Camunda
8.10. Consumers on the main/alpha channel move from 9.0.0-alpha.N to
10.0.0-alpha.N; pin to the 9.x line to stay on Camunda 8.9.

Co-Authored-By: Claude Opus 4.8 <noreply@anthropic.com>

# [9.0.0-alpha.25](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.24...v9.0.0-alpha.25) (2026-06-25)


### Features

* regenerate SDK for upstream main spec sync ([912e45e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/912e45e54c436ecc37e17c325bc3bf6b0cb1b37e))
* regenerate SDK for upstream main spec sync ([77e5dd2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/77e5dd2340cda4e1c95c0eafe4c8a9da95008abf))

# [9.0.0-alpha.24](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.23...v9.0.0-alpha.24) (2026-06-23)


### Bug Fixes

* flatten allOf composition transitively in the generator ([3f9fd6b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3f9fd6b98ef9dcbe652f1332a83178b8f292d49f)), closes [#265](https://github.com/camunda/orchestration-cluster-api-csharp/issues/265)
* resolve key constraints through nested allOf in the generator ([f493e30](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f493e3013a238a42677d4c6d65f08b6e1f534284))


### Features

* regenerate SDK for condition wait-state (upstream main sync) ([287b3d0](https://github.com/camunda/orchestration-cluster-api-csharp/commit/287b3d07be8019d876edd76bff6de746ee14a016))

# [9.0.0-alpha.23](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.22...v9.0.0-alpha.23) (2026-06-18)


### Features

* regenerate SDK for job priority-updated state and timer/signal wait-states ([6e4e1d7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6e4e1d79d348225dd50c31f5da012aebcb7bfd11))
* regenerate SDK for upstream wait-state details and job priority-updated state ([3dddcaa](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3dddcaac4d87f7ba9a3e434d474f82cccf6cdd39))

# [9.0.0-alpha.22](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.21...v9.0.0-alpha.22) (2026-06-11)


### Bug Fixes

* **gen:** count operation body/response refs when detecting orphan bases ([3449014](https://github.com/camunda/orchestration-cluster-api-csharp/commit/344901458f1bec9f4505b914aa97324ccd9446ad))
* **gen:** only suppress true discriminator-only union bases ([ee51d7f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ee51d7f639bb369a363202c34cea3062bedb7fa6))
* **gen:** suppress discriminator-only oneOf union base types ([5278690](https://github.com/camunda/orchestration-cluster-api-csharp/commit/527869017a2f24405dafc72d5ec2735db158281d))
* **gen:** suppress discriminator-only oneOf union base types ([ba5d18e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ba5d18e888cc3282c3628df526f77d9f5568f162)), closes [#255](https://github.com/camunda/orchestration-cluster-api-csharp/issues/255)

# [9.0.0-alpha.21](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.20...v9.0.0-alpha.21) (2026-06-11)


### Bug Fixes

* adopt upstream wait-state details union to unblock main build ([fb63984](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fb63984b831e75000724863f34875a4d4f965f50))
* adopt upstream wait-state details union to unblock main build ([aac1aac](https://github.com/camunda/orchestration-cluster-api-csharp/commit/aac1aac9736eddb2133e3246e834a486a30cbfa7))
* **gen:** regenerate artifacts ([ba708c0](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ba708c0edd3899089bc6f4cf26f1033fbdc62741))

# [9.0.0-alpha.20](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.19...v9.0.0-alpha.20) (2026-06-10)


### Features

* add SearchVariablesAsDtoAsync for typed variable maps ([31c96ca](https://github.com/camunda/orchestration-cluster-api-csharp/commit/31c96ca1ef5effbad1bcca33a97d5293d0f1f476))
* add SearchVariablesAsDtoAsync for typed variable maps ([d8f8e2b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d8f8e2b970a4204461dff0a75a97304d7c462517))

# [9.0.0-alpha.19](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.18...v9.0.0-alpha.19) (2026-06-09)


### Bug Fixes

* **deps:** bump camunda-schema-bundler to 2.4.3 ([197c422](https://github.com/camunda/orchestration-cluster-api-csharp/commit/197c422196f9514c9b247a4651a63d510b34e703))
* **deps:** bump camunda-schema-bundler to 2.4.3 ([1696cff](https://github.com/camunda/orchestration-cluster-api-csharp/commit/1696cffe162284c8bfae768d8bacb140b93bc26f))
* **gen:** regenerate artifacts ([eecaa06](https://github.com/camunda/orchestration-cluster-api-csharp/commit/eecaa06ff1b6a25566347b097afa4fcb00617355))
* widen integer-backed branded structs to long for ICamundaLongKey contract ([73f42ca](https://github.com/camunda/orchestration-cluster-api-csharp/commit/73f42ca8e78ad0922e833816ad5f907278043a86))

# [9.0.0-alpha.18](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.17...v9.0.0-alpha.18) (2026-06-04)


### Bug Fixes

* pass author-association to community notification workflow ([e633de5](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e633de55903e21be3c7dc5c02beaba4e72ac785d))

# [9.0.0-alpha.17](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.16...v9.0.0-alpha.17) (2026-06-04)


### Bug Fixes

* **gen:** regenerate artifacts ([f248e56](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f248e56d75ec31051e6ce55406cf803d22170d61))


### Features

* add Slack notifications for release failures and community events ([d945e1c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d945e1cab99bab4b08f1d632e9658ee94bcef327))
* add Slack notifications for release failures and community events ([b5b8a10](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b5b8a10bfcf3e5e348d9c834394288309b6eaaa7))

# [9.0.0-alpha.16](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.15...v9.0.0-alpha.16) (2026-05-18)


### Bug Fixes

* **gen:** regenerate artifacts ([8d9b85a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8d9b85af4260079fbb02c5be639c67c40c49f278))
* harden release pipeline against unreviewed file staging ([e518c39](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e518c39d88571dabc34dc14c8219ed4b65da2cb5))
* use git add -f for gitignored spec artifacts in release ([d12cddf](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d12cddf1790ace4eeade8a79940a12383bed908c))
* use git add -f for gitignored spec artifacts in release ([58381f6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/58381f6c9af5ed2e52c003c60d0fbe7d7e735fbe))

# [9.0.0-alpha.15](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.14...v9.0.0-alpha.15) (2026-05-15)


### Bug Fixes

* **gen:** regenerate artifacts ([76c4614](https://github.com/camunda/orchestration-cluster-api-csharp/commit/76c4614e17573458ba7b11c66d91e5720dd9fe08))
* sanitize remaining spec-controlled strings in generator output ([e1bbe6d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e1bbe6d8cf5fb640cc8644c379fcd989a33893a3))
* sanitize remaining spec-controlled strings in generator output ([6e9ba17](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6e9ba17ae54fecefe497b92ba1e8645d7e19e266)), closes [camunda/security-testing-findings#65](https://github.com/camunda/security-testing-findings/issues/65)

# [9.0.0-alpha.14](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.13...v9.0.0-alpha.14) (2026-05-13)


### Bug Fixes

* **gen:** regenerate artifacts ([fdd209c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fdd209cd82f9554d85608ec2a3c82caa7c99f1d9))
* resolve $ref schemas for binary detection and add SendBinaryAsync tests ([f8b0af8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f8b0af8ab5367c8e4643f40a4f688da3a66085d6))
* return byte[] for binary (octet-stream) response operations ([586a926](https://github.com/camunda/orchestration-cluster-api-csharp/commit/586a9262b2b12c7cb1f99c54279bcd32129f010a))
* return byte[] for binary (octet-stream) response operations ([e5aaaa2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e5aaaa2e199bdbdcf0ac7f19bffed9df27f43759))


### Features

* add SDK examples for new operations ([824564d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/824564d35285292eeb048423522e1c4419e0c7a4))

# [9.0.0-alpha.13](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.12...v9.0.0-alpha.13) (2026-05-11)


### Bug Fixes

* **gen:** regenerate artifacts ([6b06ee4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6b06ee4cf342b0304c9a7fe93c3a810459142ae3))
* map bare type:object schemas to object instead of empty class ([9eb35d6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9eb35d6b18723785673c2d61993ca60339dc871d))
* map bare type:object schemas to object instead of empty class ([2512e09](https://github.com/camunda/orchestration-cluster-api-csharp/commit/2512e0945479397e40b3fc3cfa5c691fba8b7810))

# [9.0.0-alpha.12](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.11...v9.0.0-alpha.12) (2026-05-08)


### Bug Fixes

* **gen:** regenerate artifacts ([d23f0cf](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d23f0cf1cd375d5feab7d6b9c61de8ba1395028b))


### Features

* generate typed enums for inline string enum properties ([6721d7d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6721d7d31906ad94e9e217200e9f7b569488091a))
* generate typed enums for inline string enum properties ([69d7086](https://github.com/camunda/orchestration-cluster-api-csharp/commit/69d7086f7a77360dd1535a4216b6752af7da4bc4)), closes [#171](https://github.com/camunda/orchestration-cluster-api-csharp/issues/171)

# [9.0.0-alpha.11](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.10...v9.0.0-alpha.11) (2026-05-08)


### Bug Fixes

* update examples to use branded type parameters ([47a7d1a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/47a7d1a0132a2a1376de69ce8837bd94f02a2d80))


### Features

* add examples for getAgentInstance and searchAgentInstances ([4aadc17](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4aadc1739c33e66b48602c5796ff71cfe3bf5828))
* upgrade bundler to 2.4.1 and update default spec ref to main ([86ad8c6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/86ad8c6b4098faef73cd62b1706d7400387d2e82))

# [9.0.0-alpha.10](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.9...v9.0.0-alpha.10) (2026-05-05)


### Bug Fixes

* Potential fix for pull request finding ([b3f6353](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b3f6353a3bd047418d852b0cd16d08587f519043))


### Features

* **worker:** support TenantIds and TenantId on JobWorkerConfig ([f34852b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f34852bd80a735ee7985d115caeff4891e0ed39d))
* **worker:** support TenantIds and TenantId on JobWorkerConfig ([bf24581](https://github.com/camunda/orchestration-cluster-api-csharp/commit/bf245814877b5bf893ce18cb6817dab0496b34ae)), closes [#120](https://github.com/camunda/orchestration-cluster-api-csharp/issues/120)

# [9.0.0-alpha.9](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.8...v9.0.0-alpha.9) (2026-05-04)


### Bug Fixes

* **gen:** regenerate artifacts ([8da4ae8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8da4ae85a1a4cf9ff0174b80ffa166901d36002f))

# [9.0.0-alpha.8](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.7...v9.0.0-alpha.8) (2026-04-30)


### Bug Fixes

* **gen:** regenerate artifacts ([d8f54bc](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d8f54bcb544c2752be6a567b0c10db4c00259d79))

# [9.0.0-alpha.7](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.6...v9.0.0-alpha.7) (2026-04-29)


### Bug Fixes

* **gen:** apply CAMUNDA_DEFAULT_TENANT_ID to ActivateJobsAsync tenantIds ([#123](https://github.com/camunda/orchestration-cluster-api-csharp/issues/123)) ([b6536ff](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b6536ffbc83b27068476406ee8deea7de048780c))
* **gen:** regenerate artifacts ([de541d3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/de541d3fe3ad8b8ae809498c0ee8836f59783ea2))

# [9.0.0-alpha.6](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.5...v9.0.0-alpha.6) (2026-04-29)


### Bug Fixes

* **gen:** regenerate artifacts ([de9b79f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/de9b79f59a328b97636154b80ef3525252acca92))

# [9.0.0-alpha.5](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.4...v9.0.0-alpha.5) (2026-04-23)


### Bug Fixes

* **generator:** sanitize spec-controlled strings against Unicode injection ([#116](https://github.com/camunda/orchestration-cluster-api-csharp/issues/116)) ([705b472](https://github.com/camunda/orchestration-cluster-api-csharp/commit/705b4728da94c53e5ac02f1734e1c78b16e680d9))

# [9.0.0-alpha.4](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.3...v9.0.0-alpha.4) (2026-04-23)


### Bug Fixes

* **gen:** regenerate artifacts ([140b000](https://github.com/camunda/orchestration-cluster-api-csharp/commit/140b000b44443a223bb294e9176642a67adb8d6a))

# [9.0.0-alpha.3](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.2...v9.0.0-alpha.3) (2026-04-14)


### Bug Fixes

* disable successComment to avoid GraphQL error on non-PR commits ([77de048](https://github.com/camunda/orchestration-cluster-api-csharp/commit/77de048e80fa438fb94afb2744f16ab6d5f6b7dd))


### Features

* begin SDK 10 development for Camunda server 8.10 ([5f61d22](https://github.com/camunda/orchestration-cluster-api-csharp/commit/5f61d22eaca7f74e81846bda22a703f35f33ce4f))


### BREAKING CHANGES

* SDK major version bumped from 9 to 10

# [9.0.0-alpha.2](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v9.0.0-alpha.1...v9.0.0-alpha.2) (2026-04-14)


### Bug Fixes

* update release process ([d559644](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d559644cf93b53eb0ee2dfef086d7c6fa1ff00fe))

# [9.0.0-alpha.1](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.38...v9.0.0-alpha.1) (2026-04-14)


### Features

* release SDK 9 for Camunda server 8.9 ([2008077](https://github.com/camunda/orchestration-cluster-api-csharp/commit/200807767858f471904ffd681d57c299fa7df281))


### BREAKING CHANGES

* SDK major version bumped from 8 to 9 to track Camunda server 8.9

# [8.9.0-alpha.38](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.37...v8.9.0-alpha.38) (2026-04-14)


### Bug Fixes

* update release process documentation ([eafeb4d](https://github.com/camunda/orchestration-cluster-api-csharp/commit/eafeb4dce5ca58806014de88f6aa2933bccb8f02))

# [8.9.0-alpha.37](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.36...v8.9.0-alpha.37) (2026-04-09)


### Bug Fixes

* **gen:** regenerate artifacts ([d3764d0](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d3764d08eee015f7393064597dad14ea3b846828))
* prefer DeployResourcesFromFiles in API spec examples ([965e492](https://github.com/camunda/orchestration-cluster-api-csharp/commit/965e4929a710eefd0b7249cdf65bd93c2d3cdd5d))

# [8.9.0-alpha.36](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.35...v8.9.0-alpha.36) (2026-04-09)


### Bug Fixes

* add missing overwrite entries and examples (green) ([f498d85](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f498d859b25e914b20482ee2d669b5d90cb473f6)), closes [#78](https://github.com/camunda/orchestration-cluster-api-csharp/issues/78)
* address PR review comments ([6efa8b4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6efa8b47886b81a16225ac896d43a78616a49b61))

# [8.9.0-alpha.35](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.34...v8.9.0-alpha.35) (2026-04-09)


### Bug Fixes

* flatten CamundaClient TOC in API docs to alphabetical list ([c086bcd](https://github.com/camunda/orchestration-cluster-api-csharp/commit/c086bcd77688c1bf70ab12d1f9199cd17b4ddc4e))

# [8.9.0-alpha.34](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.33...v8.9.0-alpha.34) (2026-04-09)


### Bug Fixes

* **gen:** regenerate artifacts ([0e01fdd](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0e01fddb10c68aa93c5fc372a96eb6a1ec3c6221))
* separate code blocks per example in IntelliSense remarks ([397c2b4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/397c2b4dd4d451358004c1d342f7d082bc17e6f8))


### Features

* include code examples in remarks for IntelliSense ([0039de7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0039de735d3730d94fd44c4a8a69491c4da72b92))

# [8.9.0-alpha.33](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.32...v8.9.0-alpha.33) (2026-04-08)


### Bug Fixes

* shorten discriminant labels for multi-entry operations ([e7b0ec2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e7b0ec2236822c53f312a6d874adcfd41a703390))


### Features

* add imports field to operation-map entries ([afcc895](https://github.com/camunda/orchestration-cluster-api-csharp/commit/afcc89567057cd307c49b610be573a513f72ab8b))

# [8.9.0-alpha.32](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.31...v8.9.0-alpha.32) (2026-04-07)


### Bug Fixes

* add validation gate for overwrite example resolution ([09cb254](https://github.com/camunda/orchestration-cluster-api-csharp/commit/09cb254bc741b3a9e4c9b1f32a030224e0a4cf5e))
* point docs-md generator at correct examples directory ([bb3c9de](https://github.com/camunda/orchestration-cluster-api-csharp/commit/bb3c9de4352b296f9e494d77af35efcfc98a5903))

# [8.9.0-alpha.31](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.30...v8.9.0-alpha.31) (2026-04-06)


### Bug Fixes

* handle YAML value tag in DocFX output ([9aecbad](https://github.com/camunda/orchestration-cluster-api-csharp/commit/9aecbad77326e6f7a390712e05bd3d98cfa4cce2))

# [8.9.0-alpha.30](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.29...v8.9.0-alpha.30) (2026-04-03)


### Bug Fixes

* sort required query params before optional in generator ([b88b5cf](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b88b5cf506c1244bc0c86eda59d791b61f7fcb65)), closes [#62](https://github.com/camunda/orchestration-cluster-api-csharp/issues/62)

# [8.9.0-alpha.29](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.28...v8.9.0-alpha.29) (2026-04-03)


### Bug Fixes

* **gen:** regenerate artifacts ([877832b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/877832bcfee413fdf4240dace9029851bcacdf18))

# [8.9.0-alpha.28](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.27...v8.9.0-alpha.28) (2026-04-03)


### Features

* add Roslyn-based API changelog tool ([d68fb52](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d68fb524844052e8168ba3cbb239e9285b94bb06))

# [8.9.0-alpha.27](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.26...v8.9.0-alpha.27) (2026-04-02)


### Bug Fixes

* address review comments on TLS handler ([20d778a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/20d778a0f2b5ef36d330ee59352b15e76c84ebbb))
* **gen:** regenerate artifacts ([30433b1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/30433b15de707184e28ffe0ef64f46a090b85e52))


### Features

* support custom TLS certificates (self-signed CA & mTLS) ([617f856](https://github.com/camunda/orchestration-cluster-api-csharp/commit/617f85686fb6fef986dc727cc9f3b5314c09822c)), closes [#54](https://github.com/camunda/orchestration-cluster-api-csharp/issues/54)

# [8.9.0-alpha.26](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.25...v8.9.0-alpha.26) (2026-04-02)


### Bug Fixes

* **gen:** regenerate artifacts ([ce960bb](https://github.com/camunda/orchestration-cluster-api-csharp/commit/ce960bbbf9ae0a7332d521cb6e941f84d2f5962a))

# [8.9.0-alpha.25](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.24...v8.9.0-alpha.25) (2026-04-02)


### Features

* inject code examples into generated SDK method XML docs ([740522b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/740522b6c11f3a2aade13135b768771a7a4e2980)), closes [#53](https://github.com/camunda/orchestration-cluster-api-csharp/issues/53)

# [8.9.0-alpha.24](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.23...v8.9.0-alpha.24) (2026-04-02)


### Bug Fixes

* **gen:** regenerate artifacts ([2b5d47a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/2b5d47ac1e17122a2ee3481bd39ddcae82a21062))
* make build warnings fatal, suppress known example warnings ([2513561](https://github.com/camunda/orchestration-cluster-api-csharp/commit/251356133267eda05ec2f5aa349bd1787106aac2)), closes [#49](https://github.com/camunda/orchestration-cluster-api-csharp/issues/49)
* skip discriminator property on derived types for .NET 10 compat ([d8d1495](https://github.com/camunda/orchestration-cluster-api-csharp/commit/d8d14955b4d32d737d186b889e8e6bf36d526d39)), closes [#38](https://github.com/camunda/orchestration-cluster-api-csharp/issues/38)

# [8.9.0-alpha.23](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.22...v8.9.0-alpha.23) (2026-04-01)


### Bug Fixes

* address PR review comments ([fc2b910](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fc2b9103821b616f496a7c1dccca4e20784ddb28))
* **gen:** regenerate artifacts ([75e13b1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/75e13b1719d249a2bfc2d1eb0b7dc3e03266edcc))
* group document operations together in operation-map ([874a5c6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/874a5c6ec4bae62891abf2f2f648d4f20b5e8a42))

# [8.9.0-alpha.22](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.21...v8.9.0-alpha.22) (2026-04-01)


### Bug Fixes

* inject default tenant ID for multipart createDeployment ([f24e052](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f24e052680dfa46569180809e375f1fc6d072b21)), closes [#40](https://github.com/camunda/orchestration-cluster-api-csharp/issues/40)


### Features

* embed specHash from spec-metadata.json in published package ([0db4ba5](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0db4ba58386c4bcf161e792e8dc1461cf5e8a807)), closes [#39](https://github.com/camunda/orchestration-cluster-api-csharp/issues/39)

# [8.9.0-alpha.21](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.20...v8.9.0-alpha.21) (2026-03-31)


### Bug Fixes

* **gen:** regenerate artifacts ([a0ea912](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a0ea9127431fc4def5511e404a084f33b4920c48))

# [8.9.0-alpha.20](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.19...v8.9.0-alpha.20) (2026-03-31)


### Bug Fixes

* build from stable/8.9 ([bc5b929](https://github.com/camunda/orchestration-cluster-api-csharp/commit/bc5b9298057ea1a568d9858fa6ea347d4a55f958))

# [8.9.0-alpha.19](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.18...v8.9.0-alpha.19) (2026-03-31)


### Bug Fixes

* harden README code injection ([6965ad6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6965ad653a9dbc725506a22afc0e6c1716965bec)), closes [#36](https://github.com/camunda/orchestration-cluster-api-csharp/issues/36)

# [8.9.0-alpha.18](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.17...v8.9.0-alpha.18) (2026-03-27)


### Bug Fixes

* **gen:** regenerate artifacts ([6a4276e](https://github.com/camunda/orchestration-cluster-api-csharp/commit/6a4276e0fcd2293604939517c9c507d297738a7f))


### Features

* heritable worker defaults via CAMUNDA_WORKER_* env vars ([3233cd7](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3233cd704a1cb7be2f7c38be7a7f4d6f509b73f2))
* support job corrections and denial in worker handlers ([f19a8bf](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f19a8bf41fd1ea83e0600820ad768975c103ef0e))

# [8.9.0-alpha.17](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.16...v8.9.0-alpha.17) (2026-03-25)


### Bug Fixes

* add IAsyncDisposable, diagnostic logging, and 30 new tests ([0b1a497](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0b1a497a99b4ea9b28cff909ffe655980df926a2))
* always throw on non-2xx HTTP responses ([36b0135](https://github.com/camunda/orchestration-cluster-api-csharp/commit/36b0135980d0088f1e995c0ac72f3c7810112631))
* remove unused Polly dependency ([b60ad0f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b60ad0f116a46253fcf6904ce1d59dd5891cd2ee))


### Features

* generate FilterProperty classes with advanced filter properties ([009b6df](https://github.com/camunda/orchestration-cluster-api-csharp/commit/009b6dffb6dcf61ba1adc14d09a98767be12680f))

# [8.9.0-alpha.16](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.15...v8.9.0-alpha.16) (2026-03-25)


### Bug Fixes

* add GroupId to CreateGroupRequest example ([8e6b004](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8e6b004826cf0999b148db286d4fed81690f38de))
* resolve PR review comments - add XML region tags, compile examples, fix types ([4e3136c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4e3136c364b3a9d38585a00c435091f079e909e1)), closes [#region](https://github.com/camunda/orchestration-cluster-api-csharp/issues/region)

# [8.9.0-alpha.15](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.14...v8.9.0-alpha.15) (2026-03-24)


### Bug Fixes

* **gen:** regenerate artifacts ([341f8e2](https://github.com/camunda/orchestration-cluster-api-csharp/commit/341f8e2e2251ee6efc2a158237023e6848b1c95a))


### Features

* generate implicit conversions and equality for union semantic key types ([fd0f0c8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fd0f0c85ff57a9d68eefd86136a39b161f1c3973))

# [8.9.0-alpha.14](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.13...v8.9.0-alpha.14) (2026-03-24)


### Bug Fixes

* build for latest stable/8.9 ([be406c4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/be406c4d04be21e61747e8c1c2b403b10c91b1ce))
* **gen:** regenerate artifacts ([05eebb6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/05eebb6cdc66cb10ca5fce5321fb7bee71ba82a7))

# [8.9.0-alpha.13](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.12...v8.9.0-alpha.13) (2026-03-24)


### Bug Fixes

* **gen:** regenerate artifacts ([e5444ee](https://github.com/camunda/orchestration-cluster-api-csharp/commit/e5444eebe2695f4750d7f8d24a72ec82fabf2285))


### Features

* segment README into per-section Docusaurus pages ([8155e96](https://github.com/camunda/orchestration-cluster-api-csharp/commit/8155e966b97243b144c7d70e9f7ccf9d0fab2cc0)), closes [#9](https://github.com/camunda/orchestration-cluster-api-csharp/issues/9)

# [8.9.0-alpha.12](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.11...v8.9.0-alpha.12) (2026-03-23)


### Bug Fixes

* build from stable/8.9 ([45033a1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/45033a16aa62bf479647f71dc4c8f8ccadae10d2))
* **gen:** regenerate artifacts ([948eb10](https://github.com/camunda/orchestration-cluster-api-csharp/commit/948eb10a6f890cd042529e07a501775e23429ca1))

# [8.9.0-alpha.11](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.10...v8.9.0-alpha.11) (2026-03-23)


### Bug Fixes

* address PR review comments ([4c0f313](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4c0f3138a2ae83d9a6b228144903d2c449c714ad))

# [8.9.0-alpha.10](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.9...v8.9.0-alpha.10) (2026-03-20)


### Bug Fixes

* **gen:** regenerate artifacts ([4e514ca](https://github.com/camunda/orchestration-cluster-api-csharp/commit/4e514ca01b59de86ccf6b8cfa6fd62b1885c5ef1))
* **gen:** regenerate SDK from stable/8.9 spec with unified namespace ([7ff87b8](https://github.com/camunda/orchestration-cluster-api-csharp/commit/7ff87b8755e42ece111ab38c78eee087c0d330d2))

# [8.9.0-alpha.9](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.8...v8.9.0-alpha.9) (2026-03-20)


### Bug Fixes

* align config defaults with JS SDK for zero-config SaaS support ([b49146c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b49146c617ddd87c2181eeb7a1ac87901301d2d9))
* correctly handle nullables ([fbf130c](https://github.com/camunda/orchestration-cluster-api-csharp/commit/fbf130c998be9b16027f50955b874665904d2e1e))
* deprecate some enum members ([f9626ca](https://github.com/camunda/orchestration-cluster-api-csharp/commit/f9626ca6acfd759a937636af09e2af02f15c3cfd))
* **gen:** regenerate artifacts ([85f9b10](https://github.com/camunda/orchestration-cluster-api-csharp/commit/85f9b10f88b343f11ff209b08236c808465b6b44))
* **gen:** regenerate artifacts ([77e8755](https://github.com/camunda/orchestration-cluster-api-csharp/commit/77e87556966019d8c9357b7a4ef538b678a0df95))
* **gen:** regenerate artifacts ([1e282c3](https://github.com/camunda/orchestration-cluster-api-csharp/commit/1e282c37a98d34e29fe27e04ffe4fd51874f2330))
* **gen:** regenerate artifacts ([3dcb2e4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3dcb2e4da61b79a432784fd376ff15999290ef26))
* **gen:** regenerate artifacts ([671da1b](https://github.com/camunda/orchestration-cluster-api-csharp/commit/671da1b02333e93de69b32dce2c2c108f683ac1b))
* **gen:** regenerate artifacts ([9606881](https://github.com/camunda/orchestration-cluster-api-csharp/commit/96068812e706b78ad5e8b0c3f1d1987008e27789))
* **gen:** regenerate artifacts ([3a98fb1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/3a98fb136b8a69000407dcd984b2573847a2b5a3))
* **gen:** regenerate artifacts ([0e75716](https://github.com/camunda/orchestration-cluster-api-csharp/commit/0e75716f2ea7b457d7cb7c6f1fab87090a5fb3fa))
* moved Camunda class func to CamundaClient to prevent namespace issues ([cc260d6](https://github.com/camunda/orchestration-cluster-api-csharp/commit/cc260d620139da91490f425b4a3c1ad5ef326910))


### Features

* add startup jitter to worker creation ([41b26aa](https://github.com/camunda/orchestration-cluster-api-csharp/commit/41b26aa1a3c521b22287f760906ef60ea5222363))
* build from latest stable/8.9 ([87fd01f](https://github.com/camunda/orchestration-cluster-api-csharp/commit/87fd01f0bee57cde10f6c5bf7a2cedf0efad0e5f))
* build from latest stable/8.9 ([786b090](https://github.com/camunda/orchestration-cluster-api-csharp/commit/786b090c900e685357dba9f32b89050de3728a78))
* emit JsonPolymorphic discriminator attributes for oneOf schemas ([b89bbf4](https://github.com/camunda/orchestration-cluster-api-csharp/commit/b89bbf4bbdd625f60741adc6db37c72da089cf66))
* support deprecated enum members ([a73006a](https://github.com/camunda/orchestration-cluster-api-csharp/commit/a73006a89a1a2c893299843735b6142bc27ed3bd))

# [8.9.0-alpha.8](https://github.com/camunda/orchestration-cluster-api-csharp/compare/v8.9.0-alpha.7...v8.9.0-alpha.8) (2026-02-17)


### Bug Fixes

* **gen:** regenerate artifacts ([2137ad1](https://github.com/camunda/orchestration-cluster-api-csharp/commit/2137ad1bb3e8269f12e04e74feb43ced15b854c3))
* use camunda-schema-bundler 1.3.3. **contains breaking type changes** ([6359740](https://github.com/camunda/orchestration-cluster-api-csharp/commit/63597400d5cda19ac040cf9ca2b0bbb5d43e9861))
