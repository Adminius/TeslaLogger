FROM neilpang/acme.sh@sha256:b0a3af2a3163ead9d35434fa117a94bed2717d893c0923e9c1e347e78cae4dc6
RUN apk add --no-cache python3
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 FLEET_CONTAINER_RUNTIME=1 AUTO_UPGRADE=0
WORKDIR /fleet
COPY scripts/ /fleet/scripts/
RUN chmod -R a+rX /fleet/scripts
ENTRYPOINT ["python3", "/fleet/scripts/stack-init.py"]
