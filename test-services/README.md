# Test services for the Restate conformance suite

These services implement the contracts of [`sdk-tests`](https://github.com/restatedev/e2e/tree/main/sdk-tests), the suite the official Restate SDKs run in CI. It starts this image once per test class and sets `SERVICES`, `PORT` and `E2E_REQUEST_SIGNING`.

CI builds this project but does not run the suite.

## Run the suite

You need Docker and Java 25 or later. The services are checked against suite v2.5 and restate-server 1.8.

1. Build the image from the repository root:

   ```bash
   docker build . -f test-services/Dockerfile -t localhost/restate-test-services-dotnet
   ```

2. Download the suite:

   ```bash
   curl -LO https://github.com/restatedev/e2e/releases/download/v2.5/sdk-tests.jar
   ```

3. Run it:

   ```bash
   java -jar sdk-tests.jar run \
     --restate-container-image=docker.restate.dev/restatedev/restate:1.8 \
     --service-container-image=localhost/restate-test-services-dotnet \
     --exclusions-file=test-services/exclusions.yaml \
     --test-suite=default
   ```

   Add `--test-name=dev.restate.sdktesting.tests.State` to run one class.

   Leave out `--test-suite` to run every mode. Add `--sequential` for the `threeNodes` mode: it starts many containers, and a single machine can start to refuse connections.

Each run writes the service and server logs of every class to `test_report/`.

## Debug one test

Start this project from your IDE. It listens on port 9080. Then run:

```bash
java -jar sdk-tests.jar debug \
  --restate-container-image=docker.restate.dev/restatedev/restate:1.8 \
  --test-suite=default --test-name=dev.restate.sdktesting.tests.State default-service=9080
```

## Exclusions

`exclusions.yaml` lists the tests that need something the SDK does not do yet, with the reason. Remove an entry when the SDK can do it.
