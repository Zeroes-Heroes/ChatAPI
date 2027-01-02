# Sync dependencies

| Dependency | Exact version | Where it is used and how it is checked |
| --- | --- | --- |
| React Native | 0.87.1 | Client; New Architecture enabled. |
| SignalR JS and its MessagePack protocol | 10.0.11 | Client hub connection. The v1 methods carry JSON strings over it. |
| react-native-sqlite-storage | 6.0.1 | Client local database, with an Android patch in `patches/`. |
| react-native-quick-crypto | 1.1.8 | Client crypto. Needs the New Architecture and RN >=0.75; peers Nitro >=0.31.2, quick-base64 >=3.0.0. |
| react-native-nitro-modules | 0.33.2 | Client; the exact dev version of Quick Crypto 1.1.8. |
| react-native-quick-base64 | 3.0.0 | Client; the lowest version Quick Crypto 1.1.8 accepts. |
| react-native-keychain | 10.0.0 | Client key storage. Needs Android SDK 23; the app's minSdk is 24. |
| RabbitMQ.Client | 7.2.2 | `Services.csproj`, used by `Services/Delivery`. |
| Microsoft.AspNetCore.SignalR.StackExchangeRedis | 8.0.6 | `Services.csproj`; the SignalR backplane for live delivery between replicas. |
| Built-in .NET AesGcm/ECDsa | net8.0 | Server; checked against Node by the cross-runtime check below. |
| Argon2id | Quick Crypto 1.1.8 | Client only: the server never receives the recovery password, so it has no Argon2 dependency. |

The unit test projects use no real broker. Delivery through RabbitMQ and between two replicas over the
Redis backplane is checked by the client repository's `scripts/end-to-end-sync.sh` (its
`docs/end-to-end-sync.md`).

Sources:

- [Quick Crypto compatibility](https://margelo.github.io/react-native-quick-crypto/docs/introduction/releases)
- [Quick Crypto 1.1.8 package](https://github.com/margelo/react-native-quick-crypto/blob/v1.1.8/packages/react-native-quick-crypto/package.json)
- [Quick Crypto 1.1.8 podspec](https://github.com/margelo/react-native-quick-crypto/blob/v1.1.8/packages/react-native-quick-crypto/QuickCrypto.podspec)
- [Keychain 10.0.0](https://github.com/oblador/react-native-keychain/releases/tag/v10.0.0)
- [RabbitMQ.Client 7.2.2 frameworks](https://www.nuget.org/packages/RabbitMQ.Client/7.2.2)

## Contract checks

The PR and promotion workflows run `dotnet run --project tests/SyncContracts -c Release` for the
standalone .NET sequence, operation result, enum and additive-field checks. This project is a console
executable outside `Turbo.sln` that links the production DTO files. The two-argument form also checks the
Node fixture and writes a result for the client verifier.

The cross-runtime checks run from sibling repositories:

```sh
cd ChatAppClient
node --experimental-strip-types scripts/check-sync-contracts.mjs prepare /tmp/chat-sync-node-fixture.json
cd ../ChatAPI
dotnet run --project tests/SyncContracts/SyncContracts.csproj -- /tmp/chat-sync-node-fixture.json /tmp/chat-sync-dotnet-result.json
cd ../ChatAppClient
node --experimental-strip-types scripts/check-sync-contracts.mjs verify /tmp/chat-sync-node-fixture.json /tmp/chat-sync-dotnet-result.json
npm exec --yes --package=typescript@6.0.3 -- tsc --ignoreConfig --strict --noEmit --target ES2020 --module ESNext --moduleResolution bundler --skipLibCheck src/Types/Sync/index.ts src/Constants/SyncProtocol.ts scripts/sync-contract-fixtures.ts
```

They cover:

1. decimal sequence boundaries and the 32 KiB request budget;
2. AES-GCM bytes, AAD, decryption and tamper rejection, and ES256/P1363 signatures in both directions;
3. names, types and nullability of every DTO, all enum values, the protocol constants and the four operation
   outcomes;
4. complete position and boundary exchanges for 301 maximum-length stream identifiers within the byte caps;
5. refusal of enum values with another case, whitespace, combinations, numbers, null and unknown names;
6. the exact recovery AAD and its AES-GCM binding, with a fixed derived key.

The generated keys are public test material. Node crypto is a reference implementation and proves nothing about
Quick Crypto on a phone. Quick Crypto, Argon2id cost and Keychain/Keystore behaviour are checked only on a
device; the client repository has a harness for it (`__tests__/native/nativeCryptoHarness.ts`), and no
result of such a run is recorded here.
