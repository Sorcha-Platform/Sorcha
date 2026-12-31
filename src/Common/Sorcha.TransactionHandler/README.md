# Sorcha.TransactionHandler

A comprehensive transaction management library for the Sorcha decentralised register platform, providing the V1 transaction model, multi-recipient payload encryption, file chunking and the encryption pipeline.

> **SEC-016 T017:** the V1 `TransactionBuilder`, `TransactionFactory`, `VersionDetector`, the binary/JSON `TransactionSerializer`s and `Transaction.SignAsync` (hardcoded Ed25519, placeholder sender) were removed as dead code. Production signing is done by the Wallet Service via `Sorcha.Cryptography`.

## Features

### Transaction Management
- **Multi-recipient Support** with per-recipient access control
- **Transaction Chaining** via previous transaction hash references

### Payload Management
- **Multi-recipient Encryption** using XChaCha20-Poly1305
- **Per-recipient Access Control** with encrypted symmetric keys
- **Payload Compression** with configurable compression levels
- **Payload Verification** with hash validation
- **Dynamic Access Management** (grant/revoke access)

## Installation

```bash
dotnet add package Sorcha.TransactionHandler
```

## Architecture

The library is organized into the following namespaces:

- **Core**: `Transaction`
- **Interfaces**: `ITransaction`, `IPayloadManager`
- **Enums**: `TransactionVersion`, `TransactionStatus`, `PayloadType`
- **Models**: `TransactionResult<T>`, `PayloadResult<T>`, `PayloadInfo`, `TransportPacket`
- **Payload**: `PayloadManager` (multi-recipient encryption and access control)

## Design Principles

1. **Immutability**: Signed transactions cannot be modified
2. **Fluent API**: Builder pattern for intuitive transaction creation
3. **Separation of Concerns**: Clean interfaces and dependency injection
4. **Backward Compatibility**: Support for legacy transaction versions
5. **Security First**: Cryptographic operations delegated to `Sorcha.Cryptography`
6. **Performance**: Binary serialization with VarInt encoding

## Dependencies

- **Sorcha.Cryptography** (>= 2.0.0): Cryptographic operations
- **.NET 10.0**: Target framework

## Testing

The library includes comprehensive test coverage:

- **47 Unit Tests**: Core transaction and builder functionality
- **28 Integration Tests**: End-to-end workflows and multi-recipient scenarios
- **34 Backward Compatibility Tests**: Version detection and factory tests
- **Total: 109 tests passing**

Run tests:

```bash
dotnet test tests/Sorcha.TransactionHandler.Tests/Sorcha.TransactionHandler.Tests.csproj
```

## Performance Benchmarks

Performance benchmarks are available using BenchmarkDotNet:

```bash
dotnet run -c Release --project tests/Sorcha.TransactionHandler.Benchmarks/Sorcha.TransactionHandler.Benchmarks.csproj
```

Benchmarks include:
- Transaction creation (with/without metadata/payloads)
- Transaction signing and verification
- Binary and JSON serialization/deserialization
- Complete workflow (create → sign → serialize → deserialize)

## API Documentation

Complete XML documentation is generated with the library. View IntelliSense in your IDE or generate documentation using tools like DocFX.

## License

MIT License - See LICENSE file for details

## Contributing

Contributions are welcome! Please ensure:
- All tests pass
- Code coverage remains >90%
- XML documentation for public APIs
- Follow existing code style

## CI/CD

The library uses GitHub Actions for automated:
- Building and testing
- NuGet package creation
- Deployment to nuget.org

See `.github/workflows/nuget-publish.yml` for pipeline configuration.

## Roadmap

- [ ] TX-016: Migration guide from embedded transactions
- [ ] TX-017: Additional code examples and tutorials
- [ ] TX-018: Integration with Sorcha services
- [ ] TX-019: Comprehensive regression testing

## Support

For issues, questions, or contributions, please visit the [GitHub repository](https://github.com/sorcha-platform/sorcha).
