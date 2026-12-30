# Todo server tests

The end-to-end tests of FeatureHub's SDKs
([todo-server-tests.yaml](https://github.com/featurehub-io/featurehub-sdk-docs/blob/main/specs/todo-server-tests.yaml)),
written with the .NET SDK. They change features in FeatureHub, wait for each change to arrive, and check that a todo server
uses it. The todo server can be this repository's (`ToDoWebApi`, or
`ToDoWebApiOpenFeature`) or any other SDK's.

You need an environment with the features `FEATURE_TITLE_TO_UPPERCASE` (boolean), `FEATURE_STRING` (string),
`FEATURE_NUMBER` (number) and `FEATURE_JSON` (JSON), and a client-evaluated API key whose service account can read,
change values, lock and unlock. The tests change these features, so do not use an environment that matters.

```
export FEATUREHUB_EDGE_URL=http://localhost:8085
export FEATUREHUB_CLIENT_API_KEY=<key>

dotnet run --project ToDoWebApi &
APP_SERVER_URL=http://localhost:8099 dotnet test TodoServerTests
```

| Variable | |
| --- | --- |
| `FEATUREHUB_EDGE_URL`, `FEATUREHUB_CLIENT_API_KEY` | required. Without them the tests are skipped, or fail if `APP_SERVER_URL` is set |
| `APP_SERVER_URL` | the todo server, `http://localhost:8099` by default |
| `FEATUREHUB_CONNECT_INTERVAL` | set this to the todo server's interval if it polls, such as `5s`. The tests then poll too, and wait longer |
| `FEATUREHUB_SNAPSHOT_URL` | read the features from the todo server instead, at `http://localhost:8099/features` |

`--filter TestCategory=todo-api` runs only those that check the todo server. Those in `featurehub-only` check the SDK's
feature updater and FeatureHub. The `e2e-tests` workflow runs them all.
