# Central Service Sample

The Whizbang central service in its dedicated shape: an ASP.NET Core app that holds the deployment's shared subject key
store, issues service tokens and audits every destroy. Whizbang ships the library (`Whizbang.Central`); this is the host a
deployment writes around it.

## Run it

The key database is a PostgreSQL database of its own, never one that holds a service's events or perspectives. The key
encryption key wraps every key the database stores, including the central service's own signing keys; keep it in a
secret store.

```sh
export Whizbang__DataProtection__KeyDatabase__ConnectionString="Host=localhost;Database=whizbang_keys;Username=...;Password=..."
export Whizbang__DataProtection__KeyDatabase__KeyEncryptionKey="$(openssl rand -base64 32)"
dotnet run --project samples/CentralService --environment Development
```

The tables are created on first use, so the host needs no startup pipeline.

## Enroll a service

Each service holds a key pair; only the public half is enrolled.

```sh
whizbang central keygen --out orders.central.pem > orders.central.pub.pem
whizbang central enroll --url http://localhost:5000 --service orders --public-key orders.central.pub.pem
```

`enroll` prints the credential id. Configure the service with it:

```json
{
  "Whizbang": {
    "Central": {
      "Client": {
        "Address": "https://central.internal",
        "Service": "orders",
        "CredentialId": "<the id enroll printed>",
        "PrivateKey": "<the contents of orders.central.pem, from a secret store>"
      }
    }
  }
}
```

and register the client: `services.AddWhizbangCentralClient();`. Grant destroy only to the service that handles erasure
requests: `--grant keys:destroy`.

The enrollment endpoints are mapped only in Development here. In production, map them behind the operator
authentication the deployment uses, or not at all.

## Keep the key encryption key in Azure Key Vault

Reference `Whizbang.Central.AzureKeyVault`, register a `TokenCredential` for the host's identity (granted wrapKey and
unwrapKey on an RSA key), and add `services.AddWhizbangCentralAzureKeyVault();` with
`Whizbang__Central__AzureKeyVault__KeyId=https://<vault>.vault.azure.net/keys/<key>`. New keys are then wrapped under
the vault's key; keys already in the database stay readable while `KeyEncryptionKey` is still set. Move them with

```sh
whizbang central migrate-keys --url http://localhost:5000 --dry-run
whizbang central migrate-keys --url http://localhost:5000
```

and remove `KeyEncryptionKey` once the dry run reports nothing left. The migration endpoints, like enrollment, belong
behind the operator authentication the deployment uses (`app.MapWhizbangCentralKeyMigration()`).
