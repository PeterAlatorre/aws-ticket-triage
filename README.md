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

The checks substitute the SDK response and exercise the request payload, valid JSON, invalid categories and priorities, and truncated output.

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
- **502 during classification** — review the application logs for a Bedrock error code, then check IAM permissions, Anthropic model access and the selected region/profile. The ticket can still be read and classification can be retried.
- **504 during classification** — check the Bedrock call and try again. The API bounds inference time to 20 seconds.
- **SQL connection errors** — check connection details, network access and database permissions. A successful liveness response does not verify SQL Server or Bedrock.

The API writes JSON logs to stdout. Running it on AWS with CloudWatch log delivery is a separate deployment exercise. This demo is designed for a loopback listener and fictional data. Configure authentication before exposing it to other users. SQL writes use parameters and preserve the first successful classification. Simultaneous first requests can call Bedrock more than once, although only one result is stored.

## AWS Technical Essentials companion

Start with the [official AWS Skill Builder course](https://skillbuilder.aws/learn/K8C2FNZM6X/aws-technical-essentials/N7Q3SXQCDY). As you work through it, map IAM to the Bedrock runtime identity, managed databases to the SQL store, and CloudWatch to the API's application logs. Reproduce one ordinary integration failure in a sandbox, diagnose it, then record the cause and fix.
