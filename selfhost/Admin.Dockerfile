FROM python:3.13-alpine@sha256:2dafa4c95926379dcc636436837cce19e084c7c42cf65f141e011529febca06e
COPY LICENSE /app/
COPY tools/access.py tools/access.example.json /app/tools/
COPY selfhost/bootstrap.py selfhost/backup.py selfhost/container_admin.py /app/selfhost/
WORKDIR /volume
ENTRYPOINT ["python3", "-B", "/app/selfhost/container_admin.py"]
