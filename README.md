# AWS Ticket Triage API

A .NET 10 portfolio project that saves fictional support tickets in SQL Server and asks Anthropic Claude on Amazon Bedrock to suggest a category and priority. Suggestions are advisory. The API does not route tickets or make changes in external systems.

## Run the local demo

Prerequisites are a current patched .NET 10 SDK/runtime and, for the smoke test, Python 3. No AWS account or database is needed for the default demo. It uses an in-memory store and deterministic rules, and the response identifies its source as `demo`.

```bash
dotnet restore src/TicketTriage.Api --locked-mode
dotnet run --project src/TicketTriage.Api --no-launch-profile --urls http://localhost:5107
```

In another terminal:

```bash
python3 scripts/smoke_test.py
```

| Method | Route | Result |
| --- | --- | --- |
| GET | `/health` | Liveness and selected adapters |
| POST | `/tickets` | Create a ticket with `title` and `description` |
| GET | `/tickets/{id}` | Read the ticket and its saved suggestion |
| POST | `/tickets/{id}/classification` | Classify once and return the stored result on subsequent requests |

## Connect SQL Server

Run [database/schema.sql](database/schema.sql) in a development SQL Server instance you control. The script creates a separate `TicketTriage` database and is safe to re-run. Use a database login with SELECT, INSERT and UPDATE permissions for `dbo.Tickets` to run the API. Keep credentials in .NET user secrets or environment variables. For example:

```bash
dotnet user-secrets set --project src/TicketTriage.Api 'ConnectionStrings:Tickets' '<your SQL Server connection string>'
ASPNETCORE_ENVIRONMENT=Development Storage__Mode=SqlServer \
  dotnet run --project src/TicketTriage.Api --no-launch-profile --urls http://localhost:5107
```

Run `python3 scripts/smoke_test.py --storage SqlServer` to test persistence with the demo classifier. Use a reachable SQL Server rather than relying on a SQL Server container emulated on Apple silicon. [Microsoft platform support](https://learn.microsoft.com/en-us/sql/linux/install-upgrade/setup?view=sql-server-ver16)

## Check the Bedrock adapter without AWS

```bash
dotnet restore tests/TicketTriage.ContractChecks --locked-mode
dotnet run --project tests/TicketTriage.ContractChecks --no-restore
```

The checks substitute the SDK response and exercise the request payload, valid JSON, invalid categories and priorities, truncated output, and classification telemetry (including provider failures and cancellation).

## Local diagnostics

The API writes structured JSON logs to stdout. Start the demo and run the smoke test using only fictional data; a classification log looks like this (the trace and duration vary):

```json
{"Category":"Program","Message":"Classification completed: source=demo result=success durationMs=0.1941 traceId=43433daf662543d39b5b00ddf615fc50","State":{"Source":"demo","Result":"success","DurationMs":0.1941,"TraceId":"43433daf662543d39b5b00ddf615fc50"}}
```

`TraceId` is the current ASP.NET activity trace ID when available; it is for log correlation, not a metric dimension. The classification event does not include ticket IDs, content, prompts, model output, provider exceptions or credentials. Avoid adding those to logs or metric tags, and use synthetic data for local checks.

To inspect live metrics locally, install the [.NET dotnet-counters tool](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-counters) if needed. While the API is running, find its PID with `dotnet-counters ps`, then run:

```bash
dotnet-counters monitor --process-id <PID> --counters TicketTriage.Classification
```

Run the smoke test or evaluation in another terminal while monitoring. The `TicketTriage.Classification` meter exposes `ticket.classification.attempts` (counter) and `ticket.classification.duration` (histogram, milliseconds). Both have only `source` (`demo` or `bedrock`) and `result` (`success`, `failure`, `timeout`, or `canceled`) tags. These signals measure classifier invocations, not end-to-end HTTP latency or persistence; missing tickets, rejected requests and previously saved classifications do not invoke the classifier. A dashboard could show attempt rate, failure/timeout/cancellation rates and duration percentiles by source. Success means the classifier returned a suggestion, not that it was saved or accurate.

## Evaluate classification quality

The versioned [synthetic ticket set](evaluations/tickets-v1.json) covers all four categories and both priorities, including deliberately ambiguous cases. Expected labels are editorial judgments, not ground truth. The evaluator creates a fresh ticket per case and sends only its title and description to the API; expected labels stay in the local report.

Start the default local demo as above, then run:

```bash
python3 scripts/evaluate.py --min-category-accuracy 0.875 --min-priority-accuracy 0.875 > /tmp/ticket-evaluation.json
cat /tmp/ticket-evaluation.json
python3 -m unittest discover -s tests -p 'test_evaluate.py' -v
```

The demo rules yield 7/8 category and 7/8 priority on v1: the ambiguous documentation question matches `invoice`, and the broad outage does not contain the exact phrase `all users`. The offline HTTP fixture checks the report, rejected and incomplete responses, thresholds, and opt-in without AWS. Existing Bedrock adapter contract checks separately exercise malformed and truncated model output.

The JSON report includes each case's expected and actual labels, reported classifier source, status, and classification HTTP request latency in milliseconds (not ticket creation). Each accuracy is correct valid classifications divided by **all** cases, so errors and invalid classifications count as incorrect for both labels. `invalid_classifications` counts malformed or incomplete successful API responses and responses whose source differs from the classifier reported by the health endpoint; `errors` includes HTTP and transport failures. A 502 can mean invalid model output **or** another classifier failure and cannot be distinguished from the API response. Latency is an individual end-to-end observation, not a benchmark.

Exit status is 0 when there are no invalid classifications or errors and both accuracy thresholds are met; 1 when these checks fail; and 2 for setup, dataset, or health-check errors. Thresholds default to 0 and accept values from 0 to 1. Save and compare reports from the same dataset version and configuration, or set thresholds based on a reviewed baseline; a label mismatch alone does not fail the default run. `--dataset` selects another versioned JSON set and `--url` selects the API. The API limits classification to 12 requests per minute, so wait for the window to reset between runs; a 429 is reported as an error. Each run creates tickets in the configured store.

GitHub Actions runs the contract checks, Python evaluator tests, and this end-to-end evaluation on pull requests and pushes to `main`. To reproduce the CI checks locally, start the API in one terminal with explicit demo settings:

```bash
ASPNETCORE_ENVIRONMENT=Development Storage__Mode=Memory Classifier__Mode=Demo \
  dotnet run --project src/TicketTriage.Api --no-launch-profile --urls http://127.0.0.1:5107
```

Then run these checks in another terminal:

```bash
dotnet restore tests/TicketTriage.ContractChecks --locked-mode
dotnet run --project tests/TicketTriage.ContractChecks --no-restore
python3 -m unittest discover -s tests -p 'test_evaluate.py' -v
python3 scripts/evaluate.py --url http://127.0.0.1:5107 \
  --min-category-accuracy 0.875 --min-priority-accuracy 0.875
```

The workflow's integration evaluation uses only the local deterministic demo classifier, in-memory storage, and synthetic dataset. Its category and priority gates each require at least 7 of 8 cases; it makes no paid API calls and performs no deployments.

This tiny, hand-labeled set and deterministic demo are regression checks, not evidence of production accuracy, fairness, robustness, or Bedrock performance. The fixture simulates API responses rather than invoking a model, and the adapter checks stub the SDK. A real Bedrock evaluation is optional: configure and start the API in Bedrock mode as described below, then explicitly run `python3 scripts/evaluate.py --allow-bedrock`. It incurs inference charges and requires authorized credentials; use only fictional data. Results and latency can vary with the model, configuration, and environment.

## Run Claude on Bedrock

Use an AWS account you control with short-lived credentials available to the AWS SDK's default credential chain. Complete Anthropic's first-time access form if required. Grant `bedrock:InvokeModel` for the chosen inference profile and its destinations. This setting uses a US cross-Region profile. Use synthetic inputs only. Bedrock charges for inference. [Model access](https://docs.aws.amazon.com/bedrock/latest/userguide/model-access.html) · [Claude model card](https://docs.aws.amazon.com/bedrock/latest/userguide/model-card-anthropic-claude-haiku-4-5.html) · [Bedrock pricing](https://aws.amazon.com/bedrock/pricing/)

```bash
ASPNETCORE_ENVIRONMENT=Development Storage__Mode=SqlServer Classifier__Mode=Bedrock \
  dotnet run --project src/TicketTriage.Api --no-launch-profile --urls http://localhost:5107
```

In another terminal:

```bash
python3 scripts/smoke_test.py --storage SqlServer --classifier Bedrock
```

The live smoke test calls Bedrock once for a new ticket. The default region and inference profile are in [appsettings.json](src/TicketTriage.Api/appsettings.json). Alternative settings can be supplied through `Bedrock__Region` and `Bedrock__ModelId`.

The live test passed in AWS CloudShell in Ohio (`us-east-2`) with SQL Server 2022 and Claude Haiku 4.5. A fictional duplicate invoice returned `billing` with `normal` priority. The same classification was read back from SQL Server and returned on a repeat request.

## Troubleshooting practice

- **400 from the API** — check the field names and lengths. The response identifies the invalid fields.
- **502 during classification** — check the classification failure signal, IAM permissions, Anthropic model access and the selected region/profile. Provider error details are not logged. The ticket can still be read and classification can be retried.
- **504 during classification** — check the Bedrock call and try again. The API bounds inference time to 20 seconds.
- **SQL connection errors** — check connection details, network access and database permissions. A successful liveness response does not verify SQL Server or Bedrock.

The API writes JSON logs to stdout. Running it on AWS with CloudWatch log delivery is a separate deployment exercise. This demo is designed for a loopback listener and fictional data. Configure authentication before exposing it to other users. SQL writes use parameters and preserve the first successful classification. Simultaneous first requests can call Bedrock more than once, although only one result is stored.

## AWS Technical Essentials companion

Start with the [official AWS Skill Builder course](https://skillbuilder.aws/learn/K8C2FNZM6X/aws-technical-essentials/N7Q3SXQCDY). As you work through it, map IAM to the Bedrock runtime identity, managed databases to the SQL store, and CloudWatch to the API's application logs. Reproduce one ordinary integration failure in a sandbox, diagnose it, then record the cause and fix.
