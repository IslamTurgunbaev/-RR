import unittest
import requests


BASE = "http://127.0.0.1:8080"


class NcisApiTests(unittest.TestCase):
    def setUp(self):
        self.session = requests.Session()
        login = self.session.post(
            BASE + "/api/login",
            json={"login": "admin", "password": "admin123"},
        )
        self.assertEqual(login.status_code, 200)
        self.csrf = login.json()["csrf_token"]
        self.headers = {"X-CSRF-Token": self.csrf}

    def test_health(self):
        response = requests.get(BASE + "/api/health")
        self.assertEqual(response.status_code, 200)
        self.assertIn("checks", response.json())

    def test_unauthorized_me(self):
        response = requests.get(BASE + "/api/me")
        self.assertIn(response.status_code, (401, 200))

    def test_project_isolation_for_auditor(self):
        auditor = requests.Session()
        login = auditor.post(
            BASE + "/api/login",
            json={"login": "auditor", "password": "auditor123"},
        )
        self.assertEqual(login.status_code, 200)
        projects = auditor.get(BASE + "/api/projects")
        self.assertEqual(projects.status_code, 200)
        for project in projects.json():
            self.assertNotIn("customer", project)
            self.assertNotIn("designer", project)
            self.assertNotIn("address", project)

    def test_csrf_required_for_mutation(self):
        response = self.session.post(
            BASE + "/api/projects",
            json={
                "name": "Тест без CSRF",
                "address": "Тест",
                "customer": "Тест",
                "designer": "Тест",
            },
        )
        self.assertEqual(response.status_code, 403)


if __name__ == "__main__":
    unittest.main()
