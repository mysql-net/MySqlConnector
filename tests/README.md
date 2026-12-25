# Tests

## Integration Tests

The `IntegrationTests` project is intended to verify that MySqlConnector performs as expected with various MySQL-compatible servers.
It also verifies that MySqlConnector and MySQL Connector/NET (MySql.Data) have similar behavior, except where MySqlConnector [fixes known bugs](https://mysqlconnector.net/tutorials/migrating-from-connector-net/#fixed-bugs) or makes other [non-backwards-compatible changes](https://mysqlconnector.net/tutorials/migrating-from-connector-net/).

The tests require a MySQL server. The simplest way to run one is with `init.ps1`, which starts a MySQL Server container (using [WSL containers](https://learn.microsoft.com/windows/wsl/) if `wslc` is installed, otherwise [Docker](https://www.docker.com/community-edition)) and creates the users, schemas, and components used by the tests:

    ./tests/init.ps1

This also configures the server with the TLS certificates in `.ci/server/certs` (which expire in December 2036; `.ci/generate-certs.sh` creates new ones), so you can set `Data.PasswordlessUser` to `no_password`, `Data.SecondaryDatabase` to `testdb2`, and `Data.CertificatesPath` (see below), and remove `CachingSha2Password`, `QueryAttributes`, and `Sha256Password` from `Data.UnsupportedFeatures`.

To test MariaDB, pass its image (and a different container name and port to run it alongside MySQL), then set `Data.UnsupportedFeatures` to the list for that version in `.github/workflows/ci.yml`:

    ./tests/init.ps1 -Image mariadb:12.3 -Name mariadb -Port 3123

Copy the file `IntegrationTests/config.json.example` to `IntegrationTests/config.json`, then edit
the `config.json` file in order to connect to your server. If you are using init.ps1
then the default options will work and do not need to be modified.
Otherwise, set the following options appropriately:

* `Data.ConnectionString`: The full connection string to your server. You should specify a database name. If the database does not exist, the test will attempt to create it.
* `Data.PasswordlessUser`: (Optional) A user account in your database with no password and no roles.
* `Data.SecondaryDatabase`: (Optional) A second database on your server that the test user has permission to access.
* `Data.CertificatesPath`: (Optional) The absolute path to the server and client certificates folder (i.e., the `.ci/server/certs` folder in this repo).
* `Data.MySqlBulkLoaderLocalCsvFile`: (Optional) The path to a test CSV file.
* `Data.MySqlBulkLoaderLocalTsvFile`: (Optional) The path to a test TSV file.
* `Data.UnsupportedFeatures`: A comma-delimited list of `ServerFeature` enum values that your test database server does *not* support
  * `CachingSha2Password`: a user named `caching-sha2-user` exists on your server and uses the `caching_sha2_password` auth plugin
  * `Ed25519`: a user named `ed25519user` exists on your server and uses the `client_ed25519` auth plugin
  * `Json`: the `JSON` data type (MySQL 5.7 and later)
  * `LargePackets`: large packets (over 4MB)
  * `Redirection`: server supports sending redirection information in a server variable in the first OK packet
  * `RoundDateTime`: server rounds `datetime` values to the specified precision (not implemented in MariaDB)
  * `RsaEncryption`: server supports RSA public key encryption (for `sha256_password` and `caching_sha2_password`)
  * `SessionTrack`: server supports `CLIENT_SESSION_TRACK` capability (MySQL 5.7 and later)
  * `Sha256Password`: a user named `sha256user` exists on your server and uses the `sha256_password` auth plugin
  * `StoredProcedures`: create and execute stored procedures
  * `Timeout`: server can cancel queries promptly (so timed tests don't time out)
  * `Tls11`: server supports TLS 1.1
  * `Tls12`: server supports TLS 1.2
  * `Tls13`: server supports TLS 1.3
  * `TlsFingerprintValidation`: server provides a hash of the TLS certificate fingerprint in the first OK packet
  * `UnixDomainSocket`: server is accessible via a Unix domain socket
  * `UuidToBin`: server supports `UUID_TO_BIN` (MySQL 8.0 and later)
  * `CancelSleepSuccessfully`: A `SLEEP` command produces a result set when it is cancelled, not an error payload.
  * `GlobalLog`: Server supports `set global general_log`.
  * `KnownCertificateAuthority`: The certificates used by the database server are trusted by the client.
  * `ParsecAuthentication`: Server supports the 'parsec' authentication plugin.
  * `QueryAttributes`: Server supports query attributes (MySQL 8.4 and later).
  * `ResetConnection`: Server supports the `COM_RESET_CONNECTION` command.
  * `StreamingResults`: The MySQL server can start streaming rows back as soon as they are available, as opposed to buffering the entire result set in memory.
  * `Vector`: Server supports the `VECTOR` SQL type.
  * `VectorType`: Server has a dedicated type on the wire for `VECTOR`.
  * `ZeroDateTime`: Server allows `0000-00-00` to be stored as `DATE` or `DATETIME`; i.e., it does _not_ have the `NO_ZERO_DATE` [SQL mode](https://dev.mysql.com/doc/refman/8.4/en/sql-mode.html#sqlmode_no_zero_date) or strict mode enabled.

## Running Tests

There are two ways to run the tests: command line and Visual Studio.

### Visual Studio 2022

After building the solution, you should see a list of tests in the Test Explorer.  Click "Run All" to run them.

### Command Line

To run the tests against MySqlConnector:

```
cd tests\IntegrationTests
dotnet test -c Release
```

To run the tests against MySql.Data:

```
cd tests\IntegrationTests
dotnet restore /p:Configuration=MySqlData && dotnet test -c MySqlData
```
