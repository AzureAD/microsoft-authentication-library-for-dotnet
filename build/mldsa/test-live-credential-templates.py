# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

"""Offline expansion checks for the expressions used by the live credential templates."""
import json
from pathlib import Path
import re
import unittest

import yaml

BUILD = Path(__file__).resolve().parent.parent
SECRETS = [
    "MSAL-ECC-E2E-P256-20261204",
    "MSAL-ECC-E2E-P384-20261204",
    "MSAL-PQC-E2E-MLDSA87-20261204",
]


def evaluate(text, variables):
    tokens = iter(re.findall(r"'[^']*'|[\w.]+|[(),]", text))

    def read(token=None):
        token = next(tokens) if token is None else token
        if token.startswith("'"):
            return token[1:-1]
        if token in ("true", "false"):
            return token == "true"
        if token in ("and", "eq", "ne", "split"):
            assert next(tokens) == "("
            arguments = []
            while True:
                arguments.append(read())
                separator = next(tokens)
                if separator == ")":
                    break
                assert separator == ","
            if token == "and":
                return all(arguments)
            if token == "eq":
                return arguments[0] == arguments[1]
            if token == "ne":
                return arguments[0] != arguments[1]
            return arguments[0].split(arguments[1])
        value = variables
        for part in token.split("."):
            value = value[part]
        return value

    value = read()
    assert next(tokens, None) is None
    return value


def expand(value, variables):
    if isinstance(value, str):
        return re.sub(r"\$\{\{\s*(.*?)\s*\}\}", lambda match: str(evaluate(match[1], variables)), value)
    if isinstance(value, list):
        result = []
        for item in value:
            if isinstance(item, dict) and len(item) == 1:
                key, content = next(iter(item.items()))
                if key.startswith("${{ if "):
                    if evaluate(key[7:-3].strip(), variables):
                        result.extend(expand(content, variables))
                    continue
                if key.startswith("${{ each "):
                    name, expression = key[9:-3].strip().split(" in ", 1)
                    for element in evaluate(expression, variables):
                        result.extend(expand(content, dict(variables, **{name: element})))
                    continue
            result.append(expand(item, variables))
        return result
    if isinstance(value, dict):
        result = {}
        selected = False
        for key, content in value.items():
            if key.startswith("${{ if "):
                selected = evaluate(key[7:-3].strip(), variables)
                if selected:
                    result.update(expand(content, variables))
            elif key == "${{ else }}":
                if not selected:
                    result.update(expand(content, variables))
            else:
                result[expand(key, variables)] = expand(content, variables)
        return result
    return value


class LiveCredentialTemplates(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.shared = yaml.safe_load((BUILD / "template-install-keyvault-secrets.yaml").read_text())
        stages = yaml.safe_load((BUILD / "mldsa" / "template-mldsa-stages.yaml").read_text())
        stage = next(iter(stages["stages"][0].values()))[0]
        cls.windows = next(job for job in stage["jobs"] if job.get("job") == "MlDsaWindows${{ layer }}")
        cls.defaults = {parameter["name"]: parameter["default"] for parameter in cls.shared["parameters"]}

    def shared_steps(self, **overrides):
        return expand(self.shared["steps"], {"parameters": dict(self.defaults, **overrides)})

    def test_default_labauth_contract(self):
        for extra in ("", ",ExtraSecret"):
            with self.subTest(extra=extra):
                steps = self.shared_steps(additionalSecrets=extra)
                self.assertEqual("LabAuth" + extra, steps[0]["inputs"]["SecretsFilter"])
                generate = next(step for step in steps if step.get("name") == "generateLabCert")
                self.assertIn("variable=certDir;isOutput=true", generate["powershell"])
                self.assertIn("variable=certPass;isSecret=true;isOutput=true", generate["powershell"])
                self.assertIn("TestCert.pfx", generate["powershell"])

    def test_false_omits_labauth_task_and_file(self):
        steps = self.shared_steps(includeLabAuth=False, additionalSecrets=",".join(SECRETS))
        self.assertEqual(SECRETS, steps[0]["inputs"]["SecretsFilter"].split(","))
        self.assertEqual("AuthSdkResourceManager", steps[0]["inputs"]["azureSubscription"])
        self.assertEqual("msidlabs", steps[0]["inputs"]["KeyVaultName"])
        self.assertEqual(1, len(steps))
        self.assertNotIn("LabAuth", yaml.safe_dump(steps))
        self.assertNotIn("TestCert.pfx", yaml.safe_dump(steps))

    def test_modes_and_cleanup_order(self):
        for layer in ("Integration", "E2E"):
            for source in ("keyVault", "keyVaultPureMlDsa", "store", "secureFile"):
                with self.subTest(layer=layer, source=source):
                    steps = expand(self.windows["steps"], {"layer": layer, "parameters": {"mldsaE2ECredentialSource": source}})
                    vault = [step for step in steps if step.get("template") == "../template-install-keyvault-secrets.yaml"]
                    cleanup = [step for step in steps if step.get("displayName") == "Remove job-owned live certificates and private keys"]
                    secure_files = [step for step in steps if step.get("task") == "DownloadSecureFile@1"]
                    enabled = layer == "E2E" and source in ("keyVault", "keyVaultPureMlDsa")
                    self.assertEqual(int(enabled), len(vault))
                    self.assertEqual(int(enabled), len(cleanup))
                    self.assertEqual(int(layer == "E2E" and source == "secureFile"), len(secure_files))
                    if not enabled:
                        continue
                    parameters = vault[0]["parameters"]
                    self.assertIs(False, parameters["includeLabAuth"])
                    secrets = SECRETS if source == "keyVault" else [
                        f"MSAL-PQC-E2E-MLDSA{strength}-{kind}"
                        for strength in (44, 65) for kind in ("Self", "Issued")
                    ]
                    self.assertEqual(secrets, parameters["additionalSecrets"].split(","))
                    installed = self.shared_steps(**parameters)
                    self.assertNotIn("TestCert.pfx", yaml.safe_dump(installed))
                    self.assertNotIn("LabAuth", yaml.safe_dump(installed))
                    self.assertEqual(secrets, [item["name"] for item in parameters["additionalCertificates"]])
                    self.assertEqual(["$(" + name + ")" for name in secrets],
                                     [step["env"]["MSAL_LIVE_CERTIFICATE_SECRET"] for step in installed[1:]])
                    self.assertEqual("always()", cleanup[0]["condition"])
                    self.assertGreaterEqual(self.windows["cancelTimeoutInMinutes"], 10)
                    consumer = next(step for step in steps if step.get("displayName") == "Strict package or authorized live cases")
                    self.assertEqual(
                        [{"CredentialId": c["name"], "Algorithm": c["algorithm"], "Thumbprint": c["thumbprint"]}
                         for c in parameters["additionalCertificates"]],
                        json.loads(consumer["env"]["MLDSA_CREDENTIALS"]))
                    publish = next(step for step in steps if step.get("task") == "PublishTestResults@2")
                    self.assertLess(steps.index(consumer), steps.index(cleanup[0]))
                    self.assertLess(steps.index(cleanup[0]), steps.index(publish))

    def test_existing_callers_keep_default(self):
        callers = []
        for path in BUILD.glob("*.yaml"):
            document = yaml.safe_load(path.read_text(encoding="utf-8-sig"))

            def visit(value):
                if isinstance(value, dict):
                    if value.get("template") == "template-install-keyvault-secrets.yaml":
                        callers.append(path.name)
                        self.assertNotIn("includeLabAuth", value.get("parameters", {}))
                    for child in value.values():
                        visit(child)
                elif isinstance(value, list):
                    for child in value:
                        visit(child)

            visit(document)
        self.assertGreaterEqual(len(callers), 5)


if __name__ == "__main__":
    unittest.main(verbosity=2)
